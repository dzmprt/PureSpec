using System.Linq.Expressions;
using System.Reflection;

namespace PureSpec;

internal static class SpecificationExpressionBuilder
{
    // Shallow compositions of simple rules have few branches to revisit.
    private const int MemoizationDepth = 12;

    public static Expression<Func<TEntity, bool>> Combine<TEntity>(
        Expression<Func<TEntity, bool>> left,
        Expression<Func<TEntity, bool>> right,
        Func<Expression, Expression, BinaryExpression> combiner,
        int leftDepth,
        int rightDepth,
        bool leftHasComplexPredicate,
        bool rightHasComplexPredicate)
    {
        var leftParameter = left.Parameters[0];
        var rightParameter = right.Parameters[0];
        var preferLeft = leftDepth >= rightDepth;
        var preferredParameter = preferLeft ? leftParameter : rightParameter;
        var otherBody = preferLeft ? right.Body : left.Body;
        var otherHasComplexPredicate = preferLeft ? rightHasComplexPredicate : leftHasComplexPredicate;

        // Composed predicates isolate writes to their argument. Keep the deeper tree intact
        // unless rebinding the other operand would collide with a parameter it already binds.
        var shareParameter = leftDepth > 0 && rightDepth > 0 && leftParameter == rightParameter;
        var canReuseParameter = shareParameter || (Math.Max(leftDepth, rightDepth) > 0
            && !HasParameterBinding(otherBody, preferredParameter, Math.Min(leftDepth, rightDepth),
                otherHasComplexPredicate));
        var parameter = canReuseParameter ? preferredParameter : Expression.Parameter(typeof(TEntity), "x");

        var leftBody = leftDepth > 0 && leftParameter == parameter
            ? left.Body
            : BindArgument(left, parameter, leftDepth, leftHasComplexPredicate);
        var rightBody = rightDepth > 0 && rightParameter == parameter
            ? right.Body
            : BindArgument(right, parameter, rightDepth, rightHasComplexPredicate);

        var combinedBody = combiner(leftBody, rightBody);

        return Expression.Lambda<Func<TEntity, bool>>(combinedBody, parameter);
    }

    public static Expression<Func<TEntity, bool>> Not<TEntity>(
        Expression<Func<TEntity, bool>> expression)
    {
        return Expression.Lambda<Func<TEntity, bool>>(Expression.Not(expression.Body), expression.Parameters);
    }

    internal static Expression BindArgument<TEntity>(
        Expression<Func<TEntity, bool>> predicate,
        ParameterExpression argument,
        int depth,
        bool hasComplexPredicate,
        bool checkBindingCollision = false)
    {
        var parameter = predicate.Parameters[0];
        // A later operand can reuse an earlier snapshot's parameter as a nested local.
        if (parameter.Type != argument.Type || (checkBindingCollision && hasComplexPredicate && parameter != argument
            && HasParameterBinding(predicate.Body, argument, depth, hasComplexPredicate)))
        {
            return Expression.Invoke(predicate, argument);
        }

        // Inline read-only predicates for LINQ providers. Invocation gives a predicate
        // its own argument storage when the body can write to or expose that storage.
        var inliner = hasComplexPredicate || depth >= MemoizationDepth
            ? new MemoizingParameterInliner(parameter, argument, hasComplexPredicate)
            : new ParameterInliner(parameter, argument);
        var body = inliner.Visit(predicate.Body);
        return inliner.RequiresInvocation ? Expression.Invoke(predicate, argument) : body!;
    }

    private static bool HasParameterBinding(
        Expression body,
        ParameterExpression parameter,
        int depth,
        bool hasComplexPredicate)
    {
        var finder = hasComplexPredicate || depth >= MemoizationDepth
            ? new MemoizingParameterBindingFinder(parameter, hasComplexPredicate)
            : new ParameterBindingFinder(parameter);
        return finder.HasBindingIn(body);
    }

    // Keep the cache off the common path for comparisons and direct member access.
    // Other bodies can contain shared subtrees even when they were supplied to the public constructor.
    public static bool IsSimple(Expression body) => body switch
    {
        BinaryExpression { Conversion: null } binary => IsSimpleOperand(binary.Left) && IsSimpleOperand(binary.Right)
            && (binary.Left != binary.Right || IsLeaf(binary.Left)),
        UnaryExpression unary => IsSimpleOperand(unary.Operand),
        _ => IsSimpleOperand(body)
    };

    private static bool IsSimpleOperand(Expression expression) =>
        IsLeaf(expression) || expression is MemberExpression { Expression: null or ParameterExpression or ConstantExpression };

    private static bool IsLeaf(Expression expression) =>
        expression is ParameterExpression or ConstantExpression or DefaultExpression;

    private static bool ShouldMemoize(Expression node, bool hasComplexPredicate) =>
        hasComplexPredicate
            ? !IsLeaf(node)
            : node.NodeType is ExpressionType.AndAlso or ExpressionType.OrElse or ExpressionType.Not;

    internal static bool HasByRefParameters(MethodBase? method) =>
        method?.GetParameters().Any(parameter => parameter.ParameterType.IsByRef) == true;

    private class ParameterBindingFinder(ParameterExpression parameter) : ExpressionVisitor
    {
        protected bool HasBinding { get; private set; }

        public bool HasBindingIn(Expression expression)
        {
            Visit(expression);
            return HasBinding;
        }

        public override Expression? Visit(Expression? node)
        {
            if (node is null || HasBinding)
            {
                return node;
            }

            HasBinding = node switch
            {
                LambdaExpression lambda => lambda.Parameters.Contains(parameter),
                BlockExpression block => block.Variables.Contains(parameter),
                // Custom nodes can hide a binding that the visitor cannot inspect.
                _ => node.NodeType == ExpressionType.Extension
            };

            return HasBinding ? node : base.Visit(node);
        }

        protected override CatchBlock VisitCatchBlock(CatchBlock node)
        {
            if (node.Variable == parameter)
            {
                HasBinding = true;
                return node;
            }

            return base.VisitCatchBlock(node);
        }
    }

    private sealed class MemoizingParameterBindingFinder(ParameterExpression parameter, bool hasComplexPredicate)
        : ParameterBindingFinder(parameter)
    {
        private readonly HashSet<Expression> _visited = new(ReferenceEqualityComparer.Instance);

        public override Expression? Visit(Expression? node) =>
            node is not null && !HasBinding && ShouldMemoize(node, hasComplexPredicate) && !_visited.Add(node)
                ? node
                : base.Visit(node);
    }

    private class ParameterInliner(
        ParameterExpression parameter,
        ParameterExpression argument) : ExpressionVisitor
    {
        public bool RequiresInvocation { get; private set; }

        public override Expression? Visit(Expression? node)
        {
            if (node is null || RequiresInvocation)
            {
                return node;
            }

            RequiresInvocation = node switch
            {
                BinaryExpression binary => binary.NodeType == ExpressionType.Assign
                    || binary.CanReduce || HasByRefParameters(binary.Method),
                UnaryExpression unary => unary.NodeType == ExpressionType.Quote
                    || unary.CanReduce || HasByRefParameters(unary.Method),
                MethodCallExpression call => CanMutateReceiver(call.Object) || HasByRefParameters(call.Method),
                MemberExpression { Member: PropertyInfo } member => CanMutateReceiver(member.Expression),
                IndexExpression index => CanMutateReceiver(index.Object) || HasByRefParameters(index.Indexer?.GetMethod),
                NewExpression creation => HasByRefParameters(creation.Constructor),
                SwitchExpression @switch => HasByRefParameters(@switch.Comparison),
                _ => node.NodeType is ExpressionType.Dynamic or ExpressionType.Extension
                    or ExpressionType.Invoke or ExpressionType.RuntimeVariables
            };

            return RequiresInvocation ? node : base.Visit(node);
        }

        protected override ElementInit VisitElementInit(ElementInit node)
        {
            if (HasByRefParameters(node.AddMethod))
            {
                RequiresInvocation = true;
                return node;
            }

            return base.VisitElementInit(node);
        }

        private bool CanMutateReceiver(Expression? receiver) =>
            parameter.Type.IsValueType && receiver?.Type.IsValueType == true;

        protected override Expression VisitParameter(ParameterExpression node) =>
            node == parameter ? argument : node;
    }

    private sealed class MemoizingParameterInliner(
        ParameterExpression parameter,
        ParameterExpression argument,
        bool hasComplexPredicate)
        : ParameterInliner(parameter, argument)
    {
        private readonly Dictionary<Expression, Expression> _rewritten = new(ReferenceEqualityComparer.Instance);

        public override Expression? Visit(Expression? node)
        {
            if (node is null || RequiresInvocation || !ShouldMemoize(node, hasComplexPredicate))
            {
                return base.Visit(node);
            }

            if (!_rewritten.TryGetValue(node, out var rewritten))
            {
                rewritten = base.Visit(node)!;
                _rewritten.Add(node, rewritten);
            }

            return rewritten;
        }
    }
}
