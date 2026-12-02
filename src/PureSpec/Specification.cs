using System.Linq.Expressions;
using System.Runtime.CompilerServices;

namespace PureSpec;

/// <summary>
/// Implements a reusable boolean rule for an entity.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
public class Specification<TEntity> : ISpecification<TEntity>
{
    private const int MaximumCompositionDepth = 512;
    private const int AllowedHeightDifference = 2;
    private const int OnePassOperatorHeight = 10;
    private const int MaximumRepeatCount = 1 << 16;
    private const int MaximumPairwiseRepeatCount = 256;

    private enum Operation : byte { None, And, Or, Not }
    private enum PredicateBuild : byte { Composition, Batch, SharedBatch }

    private static readonly EqualityComparer<(Specification<TEntity> Left, Specification<TEntity> Right)> OperandComparer =
        EqualityComparer<(Specification<TEntity> Left, Specification<TEntity> Right)>.Create(
            (first, second) => ReferenceEquals(first.Left, second.Left) && ReferenceEquals(first.Right, second.Right),
            pair => HashCode.Combine(RuntimeHelpers.GetHashCode(pair.Left), RuntimeHelpers.GetHashCode(pair.Right)));

    private readonly Operation _operation;
    private readonly PredicateBuild _predicateBuild;
    private readonly Specification<TEntity>? _left;
    private readonly Specification<TEntity>? _right;
    private readonly int _operatorHeight;
    private readonly int _compositionDepth;
    // A positive depth tells the expression builder that the argument is already isolated.
    private readonly int _bindingDepth;
    private readonly bool _hasComplexPredicate;
    private readonly Expression<Func<TEntity, bool>>? _originalPredicate;
    private Lazy<Expression<Func<TEntity, bool>>>? _composedPredicate;
    private ExpressionCompilationCache<TEntity, bool>.Entry? _predicateCompilation;
    private IncrementalPredicate? _incrementalPredicate;

    /// <summary>
    /// Gets the expression that evaluates the rule.
    /// </summary>
    /// <exception cref="InvalidOperationException">The composition exceeds the supported depth.</exception>
    public Expression<Func<TEntity, bool>> Predicate =>
        _originalPredicate ?? (Volatile.Read(ref _composedPredicate) ?? InitializePredicate()).Value;

    /// <summary>
    /// Initializes a specification with a filtering expression.
    /// </summary>
    /// <param name="predicate">The expression that defines the rule.</param>
    public Specification(Expression<Func<TEntity, bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        _originalPredicate = predicate;
        _hasComplexPredicate = !SpecificationExpressionBuilder.IsSimple(predicate.Body);
    }

    private Specification(
        Operation operation, Specification<TEntity> left, Specification<TEntity>? right = null,
        PredicateBuild predicateBuild = PredicateBuild.Composition)
    {
        _operation = operation;
        _predicateBuild = predicateBuild;
        _left = left;
        _right = right;
        _compositionDepth = Math.Max(left._compositionDepth, right?._compositionDepth ?? 0) + 1;
        _bindingDepth = right is null ? left._bindingDepth : _compositionDepth;
        _hasComplexPredicate = left._hasComplexPredicate || right?._hasComplexPredicate == true;
        _operatorHeight = right is null ? 0 : Math.Max(left.Height(operation), right.Height(operation)) + 1;
    }

    private Lazy<Func<TEntity, bool>>? _compiledFunc;
    private ExpressionCompilationCache<TEntity, bool>.Entry PredicateCompilation =>
        Volatile.Read(ref _predicateCompilation) ?? CachePredicateCompilation();

    private Expression<Func<TEntity, bool>> CompilablePredicate =>
        _hasComplexPredicate ? PredicateCompilation.Rewritten : _originalPredicate!;

    private ExpressionCompilationCache<TEntity, bool>.Entry CachePredicateCompilation()
    {
        var compilation = ExpressionCompilationCache<TEntity, bool>.Get(_originalPredicate!);
        Volatile.Write(ref _predicateCompilation, compilation);
        return compilation;
    }

    /// <summary>
    /// Gets the compiled rule delegate.
    /// </summary>
    /// <returns>A delegate that evaluates the rule.</returns>
    public Func<TEntity, bool> ToFunc() => (Volatile.Read(ref _compiledFunc) ?? InitializeDelegate()).Value;

    private Lazy<Expression<Func<TEntity, bool>>> InitializePredicate()
    {
        var predicate = new Lazy<Expression<Func<TEntity, bool>>>(BuildPredicate);
        return Interlocked.CompareExchange(ref _composedPredicate, predicate, null) ?? predicate;
    }

    private Lazy<Func<TEntity, bool>> InitializeDelegate()
    {
        var compiled = _left is null ? PredicateCompilation.Compilation : new Lazy<Func<TEntity, bool>>(Compile);
        return Interlocked.CompareExchange(ref _compiledFunc, compiled, null) ?? compiled;
    }

    /// <summary>
    /// Determines whether an entity satisfies the rule.
    /// </summary>
    /// <param name="entity">The entity to evaluate.</param>
    /// <returns><see langword="true"/> when the entity satisfies the rule.</returns>
    public bool IsSatisfiedBy(TEntity entity) => ToFunc()(entity);

    /// <summary>
    /// Combines rules using logical AND, evaluating them in enumeration order.
    /// An empty sequence produces a rule that always returns <see langword="true"/>.
    /// </summary>
    /// <param name="specifications">The rules to combine.</param>
    /// <returns>A specification that satisfies all the rules.</returns>
    public static Specification<TEntity> AndAll(IEnumerable<ISpecification<TEntity>> specifications) =>
        CombineAll(specifications, Operation.And);

    /// <summary>
    /// Combines rules using logical OR, evaluating them in enumeration order.
    /// An empty sequence produces a rule that always returns <see langword="false"/>.
    /// </summary>
    /// <param name="specifications">The rules to combine.</param>
    /// <returns>A specification that satisfies any of the rules.</returns>
    public static Specification<TEntity> OrAll(IEnumerable<ISpecification<TEntity>> specifications) =>
        CombineAll(specifications, Operation.Or);

    /// <summary>
    /// Combines this rule with another rule using logical OR.
    /// </summary>
    /// <param name="other">The rule to combine with this rule.</param>
    /// <returns>A specification that satisfies either rule.</returns>
    public ISpecification<TEntity> Or(ISpecification<TEntity> other)
    {
        ArgumentNullException.ThrowIfNull(other, nameof(other));
        return Combine(other, Operation.Or);
    }

    /// <summary>
    /// Combines this rule with the negation of another rule using logical OR.
    /// </summary>
    /// <param name="other">The rule to negate and combine with this rule.</param>
    /// <returns>A specification that satisfies this rule or not the other rule.</returns>
    public ISpecification<TEntity> OrNot(ISpecification<TEntity> other)
    {
        ArgumentNullException.ThrowIfNull(other, nameof(other));
        return Combine(other, Operation.Or, negateRight: true);
    }

    /// <summary>
    /// Creates a specification that negates this rule.
    /// </summary>
    /// <returns>A specification with the negated rule.</returns>
    public ISpecification<TEntity> Not()
    {
        return new Specification<TEntity>(Operation.Not, AsSpecification(this));
    }

    /// <summary>
    /// Combines this rule with another rule using logical AND.
    /// </summary>
    /// <param name="other">The rule to combine with this rule.</param>
    /// <returns>A specification that satisfies both rules.</returns>
    public ISpecification<TEntity> And(ISpecification<TEntity> other)
    {
        ArgumentNullException.ThrowIfNull(other, nameof(other));
        return Combine(other, Operation.And);
    }

    /// <summary>
    /// Combines this rule with the negation of another rule using logical AND.
    /// </summary>
    /// <param name="other">The rule to negate and combine with this rule.</param>
    /// <returns>A specification that satisfies this rule and not the other rule.</returns>
    public ISpecification<TEntity> AndNot(ISpecification<TEntity> other)
    {
        ArgumentNullException.ThrowIfNull(other, nameof(other));
        return Combine(other, Operation.And, negateRight: true);
    }

    private Specification<TEntity> Combine(
        ISpecification<TEntity> other,
        Operation operation,
        bool negateRight = false)
    {
        var left = AsSpecification(this);
        var right = AsSpecification(other);
        if (negateRight)
        {
            right = new Specification<TEntity>(Operation.Not, right);
        }

        var combined = Join(operation, left, right);
        if (combined._operatorHeight >= OnePassOperatorHeight)
        {
            combined._incrementalPredicate = left._incrementalPredicate ?? right._incrementalPredicate;
            if (combined._incrementalPredicate is null
                && (Volatile.Read(ref left._composedPredicate)?.IsValueCreated == true
                    || Volatile.Read(ref right._composedPredicate)?.IsValueCreated == true))
            {
                combined._incrementalPredicate = new IncrementalPredicate();
            }
        }

        return combined;
    }

    private static Specification<TEntity> AsSpecification(
        ISpecification<TEntity> specification,
        Func<Expression<Func<TEntity, bool>>, Specification<TEntity>>? wrapPredicate = null)
    {
        if (specification.GetType() == typeof(Specification<TEntity>))
        {
            return (Specification<TEntity>)specification;
        }

        var predicate = specification.Predicate;
        // A derived class can supply a different predicate through ISpecification.
        return specification is Specification<TEntity> native && ReferenceEquals(native.Predicate, predicate)
            ? native
            : wrapPredicate?.Invoke(predicate) ?? new Specification<TEntity>(predicate);
    }

    private static Specification<TEntity> CombineAll(
        IEnumerable<ISpecification<TEntity>> specifications,
        Operation operation)
    {
        ArgumentNullException.ThrowIfNull(specifications);

        var rules = specifications.TryGetNonEnumeratedCount(out var count)
            ? new List<Specification<TEntity>>(count)
            : new List<Specification<TEntity>>();
        HashSet<Specification<TEntity>>? uniqueRules = new(ReferenceEqualityComparer.Instance);
        Dictionary<Expression<Func<TEntity, bool>>, Specification<TEntity>>? adapted = null;
        Func<Expression<Func<TEntity, bool>>, Specification<TEntity>> wrapPredicate = WrapPredicate;
        var containsComposition = false;
        foreach (var specification in specifications)
        {
            if (specification is null)
            {
                throw new ArgumentException("The sequence contains a null specification.", nameof(specifications));
            }

            var rule = AsSpecification(specification, wrapPredicate);
            rules.Add(rule);
            containsComposition |= rule._left is not null;
            if (uniqueRules?.Add(rule) == false)
            {
                uniqueRules = null;
            }
        }

        if (rules.Count == 0)
        {
            return operation == Operation.And ? new(_ => true) : new(_ => false);
        }

        // A single-item batch exposes the predicate without the subclass's interface overrides.
        if (rules.Count == 1 && rules[0].GetType() != typeof(Specification<TEntity>))
        {
            return new Specification<TEntity>(rules[0].Predicate);
        }

        // Only repeated inputs can produce the same pair of children in multiple ranges.
        var joined = uniqueRules is null
            ? new Dictionary<(Specification<TEntity>, Specification<TEntity>), Specification<TEntity>>(OperandComparer)
            : null;
        // Composed inputs can share subtrees even when their roots are distinct.
        var predicateBuild = joined is null && !containsComposition ? PredicateBuild.Batch : PredicateBuild.SharedBatch;
        return BuildRange(0, rules.Count);

        Specification<TEntity> WrapPredicate(Expression<Func<TEntity, bool>> predicate)
        {
            ArgumentNullException.ThrowIfNull(predicate);
            adapted ??= new(ReferenceEqualityComparer.Instance);
            if (!adapted.TryGetValue(predicate, out var rule))
            {
                rule = new Specification<TEntity>(predicate);
                adapted.Add(predicate, rule);
            }

            return rule;
        }

        Specification<TEntity> BuildRange(int start, int length)
        {
            if (length == 1)
            {
                return rules[start];
            }

            var half = length / 2;
            var left = BuildRange(start, half);
            var right = BuildRange(start + half, length - half);
            if (joined?.TryGetValue((left, right), out var existing) == true)
            {
                return existing;
            }

            var combined = Join(operation, left, right, predicateBuild);
            joined?.Add((left, right), combined);
            return combined;
        }
    }

    private Func<TEntity, bool> Compile()
    {
        EnsureSupportedDepth();
        return new CompositionCompiler().Compile(this);
    }

    private sealed class CompositionCompiler
    {
        private readonly HashSet<Specification<TEntity>> _visited = new(ReferenceEqualityComparer.Instance);
        private HashSet<Specification<TEntity>>? _delegated;
        private Dictionary<Specification<TEntity>, Func<TEntity, bool>>? _delegates;
        private bool _hasRewrittenLeaves;

        public Func<TEntity, bool> Compile(Specification<TEntity> root)
        {
            FindSharedNodes(root);
            // Compile ordinary branches together. Calls mark the boundaries of shared sections.
            return _delegated is not null || _hasRewrittenLeaves ? CompileSection(root) : root.Predicate.Compile();
        }

        private void FindSharedNodes(Specification<TEntity> rule)
        {
            if (rule._left is null && !rule._hasComplexPredicate)
            {
                return;
            }

            if ((rule._left is not null && Volatile.Read(ref rule._compiledFunc)?.IsValueCreated == true)
                || !_visited.Add(rule))
            {
                (_delegated ??= new(ReferenceEqualityComparer.Instance)).Add(rule);
                return;
            }

            if (rule._left is null)
            {
                _hasRewrittenLeaves |= rule.CompilablePredicate != rule._originalPredicate;
                return;
            }

            FindSharedNodes(rule._left);
            if (rule._right is not null)
            {
                FindSharedNodes(rule._right);
            }
        }

        private Func<TEntity, bool> CompileSection(Specification<TEntity> rule)
        {
            var repeated = rule;
            var count = 1;
            while (count < MaximumRepeatCount && repeated._operation == rule._operation
                && repeated._right is not null && ReferenceEquals(repeated._left, repeated._right)
                && Volatile.Read(ref repeated._compiledFunc)?.IsValueCreated != true)
            {
                repeated = repeated._right;
                count *= 2;
            }

            if (count > 1)
            {
                var shortCircuit = rule._operation == Operation.Or;
                if (count <= MaximumPairwiseRepeatCount)
                {
                    var half = GetDelegate(rule._right!);
                    return shortCircuit
                        ? entity => half(entity) || half(entity)
                        : entity => half(entity) && half(entity);
                }

                var operand = GetDelegate(repeated);
                return entity =>
                {
                    for (var index = 0; index < count; index++)
                    {
                        if (operand(entity) == shortCircuit)
                        {
                            return shortCircuit;
                        }
                    }

                    return !shortCircuit;
                };
            }

            var parameter = Expression.Parameter(typeof(TEntity), "x");
            return Expression.Lambda<Func<TEntity, bool>>(BuildBody(rule, parameter), parameter).Compile();
        }

        private Expression BuildOperand(Specification<TEntity> rule, ParameterExpression parameter)
        {
            if (_delegated?.Contains(rule) != true)
            {
                return BuildBody(rule, parameter);
            }

            return Expression.Invoke(Expression.Constant(GetDelegate(rule)), parameter);
        }

        private Func<TEntity, bool> GetDelegate(Specification<TEntity> rule)
        {
            var compiled = Volatile.Read(ref rule._compiledFunc);
            if (compiled?.IsValueCreated == true)
            {
                return compiled.Value;
            }

            var delegates = _delegates ??= new(ReferenceEqualityComparer.Instance);
            if (!delegates.TryGetValue(rule, out var predicate))
            {
                predicate = rule._left is null ? rule.ToFunc() : CompileAndCacheSection(rule);
                delegates.Add(rule, predicate);
            }

            return predicate;
        }

        private Func<TEntity, bool> CompileAndCacheSection(Specification<TEntity> rule)
        {
            var predicate = CompileSection(rule);
            // A parent may compile the same section concurrently with an explicit ToFunc call.
            Interlocked.CompareExchange(ref rule._compiledFunc, new Lazy<Func<TEntity, bool>>(predicate), null);
            return predicate;
        }

        private Expression BuildBody(Specification<TEntity> rule, ParameterExpression parameter)
        {
            if (rule._left is null)
            {
                var predicate = rule._originalPredicate!;
                // A rewritten leaf already contains compiled sections. Reuse its delegate across compositions.
                return rule.CompilablePredicate != predicate
                    ? Expression.Invoke(Expression.Constant(rule.ToFunc()), parameter)
                    : SpecificationExpressionBuilder.BindArgument(predicate, parameter, 0, rule._hasComplexPredicate);
            }

            var left = BuildOperand(rule._left, parameter);
            return rule._operation switch
            {
                Operation.And => Expression.AndAlso(left, BuildOperand(rule._right!, parameter)),
                Operation.Or => Expression.OrElse(left, BuildOperand(rule._right!, parameter)),
                _ => Expression.Not(left)
            };
        }
    }

    private void EnsureSupportedDepth()
    {
        if (_compositionDepth > MaximumCompositionDepth)
        {
            throw new InvalidOperationException(
                $"The specification exceeds the maximum composition depth of {MaximumCompositionDepth}. " +
                "Reduce the nesting of AND, OR, and NOT operations.");
        }
    }

    private Expression<Func<TEntity, bool>> BuildPredicate()
    {
        EnsureSupportedDepth();
        if (_incrementalPredicate is { } incremental)
        {
            return incremental.Build(this);
        }

        if (_predicateBuild == PredicateBuild.Batch)
        {
            return BuildBatchPredicate(null);
        }

        var left = _left!;
        var right = _right;
        // A large cold chain can bind its leaves once without caching all intermediate expressions.
        // Keep the existing merge path when either child already has a materialized predicate.
        if (_predicateBuild == PredicateBuild.SharedBatch || (_operatorHeight >= OnePassOperatorHeight && right is not null
            && Volatile.Read(ref left._composedPredicate)?.IsValueCreated != true
            && Volatile.Read(ref right._composedPredicate)?.IsValueCreated != true))
        {
            return BuildBatchPredicate(new Dictionary<Specification<TEntity>, Expression>(ReferenceEqualityComparer.Instance));
        }

        return right is null
            ? SpecificationExpressionBuilder.Not(left.Predicate)
            : SpecificationExpressionBuilder.Combine(left.Predicate, right.Predicate,
                _operation == Operation.And ? Expression.AndAlso : Expression.OrElse,
                left._bindingDepth, right._bindingDepth, left._hasComplexPredicate, right._hasComplexPredicate);
    }

    private Expression<Func<TEntity, bool>> BuildBatchPredicate(Dictionary<Specification<TEntity>, Expression>? bodies)
    {
        var parameter = Expression.Parameter(typeof(TEntity), "x");
        Func<Specification<TEntity>, Expression> buildChild = null!;
        buildChild = BuildBody;
        return Expression.Lambda<Func<TEntity, bool>>(BuildBody(this), parameter);

        Expression BuildBody(Specification<TEntity> rule)
        {
            if (bodies?.TryGetValue(rule, out var existing) == true)
            {
                return existing;
            }

            var body = rule.BindBody(parameter, buildChild);
            bodies?.Add(rule, body);
            return body;
        }
    }

    private Expression BindBody(
        ParameterExpression parameter, Func<Specification<TEntity>, Expression> buildChild, bool checkBindingCollision = false)
    {
        if (_left is null)
        {
            return SpecificationExpressionBuilder.BindArgument(
                _originalPredicate!, parameter, 0, _hasComplexPredicate, checkBindingCollision);
        }

        var left = buildChild(_left);
        return _operation switch
        {
            Operation.And => Expression.AndAlso(left, buildChild(_right!)),
            Operation.Or => Expression.OrElse(left, buildChild(_right!)),
            _ => Expression.Not(left)
        };
    }

    // Successive snapshots use the same parameter and reuse unchanged nodes after balancing.
    private sealed class IncrementalPredicate
    {
        private readonly ParameterExpression _parameter = Expression.Parameter(typeof(TEntity), "x");
        private readonly ConditionalWeakTable<Specification<TEntity>, Expression> _bodies = new();
        private readonly Func<Specification<TEntity>, Expression> _buildChild;
        private readonly ConditionalWeakTable<Specification<TEntity>, Expression>.CreateValueCallback _bindBody;

        public IncrementalPredicate()
        {
            _buildChild = GetBody;
            _bindBody = rule => rule.BindBody(_parameter, _buildChild, checkBindingCollision: true);
        }

        public Expression<Func<TEntity, bool>> Build(Specification<TEntity> rule) =>
            Expression.Lambda<Func<TEntity, bool>>(GetBody(rule), _parameter);

        private Expression GetBody(Specification<TEntity> rule) => _bodies.GetValue(rule, _bindBody);
    }

    private int Height(Operation operation) => _operation == operation ? _operatorHeight : 0;

    // Join and rotate only through nodes with the same operator. The operands keep their
    // left-to-right order, and all other operations and user expressions act as leaves.
    private static Specification<TEntity> Join(
        Operation operation, Specification<TEntity> left, Specification<TEntity> right,
        PredicateBuild predicateBuild = PredicateBuild.Composition)
    {
        var leftHeight = left.Height(operation);
        var rightHeight = right.Height(operation);
        if (leftHeight > rightHeight + AllowedHeightDifference)
        {
            return Balance(operation, left._left!, Join(operation, left._right!, right, predicateBuild), predicateBuild);
        }

        if (rightHeight > leftHeight + AllowedHeightDifference)
        {
            return Balance(operation, Join(operation, left, right._left!, predicateBuild), right._right!, predicateBuild);
        }

        return new Specification<TEntity>(operation, left, right, predicateBuild);
    }

    private static Specification<TEntity> Balance(
        Operation operation, Specification<TEntity> left, Specification<TEntity> right, PredicateBuild predicateBuild)
    {
        var leftHeight = left.Height(operation);
        var rightHeight = right.Height(operation);
        if (leftHeight > rightHeight + AllowedHeightDifference)
        {
            var first = left._left!;
            var middle = left._right!;
            return first.Height(operation) >= middle.Height(operation)
                ? new(operation, first, new(operation, middle, right, predicateBuild), predicateBuild)
                : new(operation, new(operation, first, middle._left!, predicateBuild),
                    new(operation, middle._right!, right, predicateBuild), predicateBuild);
        }

        if (rightHeight > leftHeight + AllowedHeightDifference)
        {
            var middle = right._left!;
            var last = right._right!;
            return last.Height(operation) >= middle.Height(operation)
                ? new(operation, new(operation, left, middle, predicateBuild), last, predicateBuild)
                : new(operation, new(operation, left, middle._left!, predicateBuild),
                    new(operation, middle._right!, last, predicateBuild), predicateBuild);
        }

        return new Specification<TEntity>(operation, left, right, predicateBuild);
    }

    /// <summary>
    /// Creates a projection that keeps this rule.
    /// </summary>
    /// <typeparam name="TResult">The projected result type.</typeparam>
    /// <param name="selector">The expression that selects the result.</param>
    /// <returns>A composition of this specification and the projection.</returns>
    public ISpecificationProjection<TEntity, TResult> Project<TResult>(Expression<Func<TEntity, TResult>> selector)
    {
        return new SpecificationProjection<TEntity, TResult>(this, selector);
    }
}
