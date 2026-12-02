using System.Linq.Expressions;

namespace PureSpec.Tests;

public sealed class SpecificationDepthTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BatchCompositionKeepsRuleOrderAndShortCircuiting(bool useAnd)
    {
        var enumerations = 0;
        var visited = new List<int>();
        Func<int, bool> evaluate = index =>
        {
            visited.Add(index);
            return (index < 30) == useAnd;
        };
        IEnumerable<ISpecification<int>> Rules()
        {
            enumerations++;
            for (var index = 0; index < 65; index++)
            {
                var operand = index;
                yield return new Specification<int>(_ => evaluate(operand));
            }
        }

        var batch = useAnd ? Specification<int>.AndAll(Rules()) : Specification<int>.OrAll(Rules());

        Assert.Equal(1, enumerations);
        Assert.Equal(!useAnd, batch.IsSatisfiedBy(0));
        Assert.Equal(Enumerable.Range(0, 31), visited);

        visited.Clear();
        Assert.Equal(!useAnd, batch.Predicate.Compile()(0));
        Assert.Equal(Enumerable.Range(0, 31), visited);
        Assert.Equal(1, enumerations);
    }

    [Fact]
    public void BatchCompositionCanJoinPreviouslyComposedRules()
    {
        var leaf = new Specification<int>(value => value > 0);
        var original = Specification<int>.AndAll(Enumerable.Repeat(leaf, 10_000));
        var batch = Specification<int>.AndAll([leaf, original, leaf]).And(leaf);

        Assert.InRange(GetLogicalDepth(batch.Predicate.Body), 1, 20);
        Assert.True(batch.IsSatisfiedBy(1));
        Assert.False(batch.IsSatisfiedBy(0));
    }

    [Fact]
    public void BatchCompositionSupportsEmptyAndSingleItemSequences()
    {
        var leaf = new Specification<int>(value => value > 0);

        Assert.True(Specification<int>.AndAll([]).IsSatisfiedBy(0));
        Assert.False(Specification<int>.OrAll([]).IsSatisfiedBy(0));
        Assert.Same(leaf, Specification<int>.AndAll([leaf]));
        Assert.Same(leaf, Specification<int>.OrAll([leaf]));
        Assert.Throws<ArgumentNullException>(() => Specification<int>.AndAll(null!));
        Assert.Throws<ArgumentException>(() => Specification<int>.OrAll([leaf, null!]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BatchCompositionSharesEquivalentRangesOfRepeatedRules(bool useAnd)
    {
        var visits = 0;
        var counter = new VisitCounter(() => ++visits == 3 ? !useAnd : useAnd);
        var predicate = Expression.Lambda<Func<int, bool>>(
            Expression.Property(Expression.Constant(counter), nameof(VisitCounter.Next)),
            Expression.Parameter(typeof(int), "value"));
        var repeated = Enumerable.Repeat(new Specification<int>(predicate), 16_384);
        var batch = useAnd ? Specification<int>.AndAll(repeated) : Specification<int>.OrAll(repeated);
        var before = GC.GetAllocatedBytesForCurrentThread();

        var compiled = batch.ToFunc();

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
        var body = Assert.IsAssignableFrom<BinaryExpression>(batch.Predicate.Body);
        Assert.Same(body.Left, body.Right);
        Assert.Equal(!useAnd, compiled(0));
        Assert.Equal(3, visits);
    }

    [Theory]
    [InlineData(32, true)]
    [InlineData(64, true)]
    [InlineData(64, false)]
    [InlineData(4_096, true)]
    [InlineData(4_096, false)]
    public void RepeatedPredicatesPreserveEachOccurrenceAndShortCircuiting(int count, bool useAnd)
    {
        var visits = 0;
        var stopAt = 3;
        var counter = new VisitCounter(() => ++visits == stopAt ? !useAnd : useAnd);
        var predicate = Expression.Lambda<Func<int, bool>>(
            Expression.Property(Expression.Constant(counter), nameof(VisitCounter.Next)),
            Expression.Parameter(typeof(int), "value"));
        var rules = Enumerable.Repeat(new Specification<int>(predicate), count);
        var batch = useAnd ? Specification<int>.AndAll(rules) : Specification<int>.OrAll(rules);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var compiled = batch.ToFunc();

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 16_000);
        Assert.Equal(!useAnd, compiled(0));
        Assert.Equal(3, visits);

        visits = 0;
        stopAt = count + 1;
        Assert.Equal(useAnd, compiled(0));
        Assert.Equal(count, visits);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LargeBatchBuildsItsPredicateInOnePassAndIsolatesWrites(bool includeComposition)
    {
        var rules = Enumerable.Range(0, 4_096).Select(index =>
        {
            var value = Expression.Parameter(typeof(int), "value");
            return new Specification<int>(Expression.Lambda<Func<int, bool>>(
                Expression.GreaterThan(value, Expression.Constant(index)), value));
        }).ToArray();
        var writesArgument = new Specification<int>(value => int.TryParse("0", out value));
        var first = includeComposition ? writesArgument.Not().Not() : writesArgument;
        var batch = Specification<int>.AndAll([first, .. rules]);
        var before = GC.GetAllocatedBytesForCurrentThread();

        var predicate = batch.Predicate;

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 3_000_000);
        var compiled = predicate.Compile();
        Assert.True(compiled(4_096));
        Assert.False(compiled(4_095));
    }

    [Fact]
    public void BatchReusesAdapterPredicatesAndReadsEveryOccurrence()
    {
        const int ruleCount = 16_384;
        var reads = 0;
        Expression<Func<int, bool>> positive = value => value > 0;
        Expression<Func<int, bool>> greaterThanOne = value => value > 1;
        var adapted = new AdaptedSpecification(() => ++reads < ruleCount ? positive : greaterThanOne);
        var batch = Specification<int>.AndAll(Enumerable.Repeat(adapted, ruleCount));
        var before = GC.GetAllocatedBytesForCurrentThread();

        var compiled = batch.ToFunc();

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
        Assert.Equal(ruleCount, reads);
        Assert.False(compiled(1));
        Assert.True(compiled(2));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LongChainsProduceShallowPredicates(bool append)
    {
        var leaf = new Specification<int>(value => value > 0);
        ISpecification<int> chain = leaf;
        for (var index = 1; index < 100_000; index++)
        {
            chain = append ? chain.And(leaf) : leaf.Or(chain);
        }

        Assert.InRange(GetLogicalDepth(chain.Predicate.Body), 1, 32);
        Assert.True(chain.IsSatisfiedBy(1));
        Assert.False(chain.IsSatisfiedBy(0));
    }

    [Fact]
    public void LongChainBindsItsLeavesOnceAndIsolatesWrites()
    {
        const int count = 4_096;
        var rules = Enumerable.Range(0, count)
            .Select(index => new Specification<int>(value => value > index))
            .ToArray();
        ISpecification<int> chain = new Specification<int>(value => int.TryParse("0", out value));
        var beforeConstruction = GC.GetAllocatedBytesForCurrentThread();
        foreach (var rule in rules)
        {
            chain = chain.And(rule);
        }

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - beforeConstruction, 0, 12_000_000);
        var beforePredicate = GC.GetAllocatedBytesForCurrentThread();
        var predicate = chain.Predicate;

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - beforePredicate, 0, 3_000_000);
        var compiled = predicate.Compile();
        Assert.True(compiled(count));
        Assert.False(compiled(count - 1));
    }

    [Fact]
    public void ReadingSuccessivePredicatesReusesTheUnchangedPartsOfALongChain()
    {
        const int count = 2_048;
        var rules = Enumerable.Range(0, count)
            .Select(index => new Specification<int>(value => value > index))
            .ToArray();
        ISpecification<int> chain = new Specification<int>(value => int.TryParse("0", out value));
        Expression<Func<int, bool>>? earlier = null;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < count; index++)
        {
            chain = chain.And(rules[index]);
            var snapshot = chain.Predicate;
            if (index == count / 2 - 1)
            {
                earlier = snapshot;
            }
        }

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 20_000_000);
        Assert.Same(earlier!.Parameters[0], chain.Predicate.Parameters[0]);
        Assert.True(earlier.Compile()(count / 2));
        Assert.False(chain.Predicate.Compile()(count / 2));
        Assert.True(chain.IsSatisfiedBy(count));
    }

    [Fact]
    public void IncrementalPredicatesPreserveNestedParameterBindings()
    {
        var leaf = new Specification<int>(value => value > 0);
        ISpecification<int> chain = leaf;
        for (var index = 0; index < 1_024; index++)
        {
            chain = chain.And(leaf);
            _ = chain.Predicate;
        }

        var nestedParameter = chain.Predicate.Parameters[0];
        var input = Expression.Parameter(typeof(int), "input");
        var inner = Expression.Lambda<Func<int, bool>>(Expression.GreaterThan(input, nestedParameter), nestedParameter);
        var any = Expression.Call(typeof(Enumerable), nameof(Enumerable.Any), [typeof(int)], Expression.Constant(new[] { 0 }), inner);
        var combined = chain.And(new Specification<int>(Expression.Lambda<Func<int, bool>>(any, input)));

        Assert.Same(nestedParameter, combined.Predicate.Parameters[0]);
        Assert.True(combined.Predicate.Compile()(1));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BalancingKeepsOperandOrderAndShortCircuiting(bool useAnd)
    {
        var visited = new List<int>();
        bool Visit(int index)
        {
            visited.Add(index);
            return (index < 30) == useAnd;
        }

        Func<int, bool> visit = Visit;
        var first = new Specification<int>(value => visit(0));
        ISpecification<int> chain = first;
        for (var index = 1; index < 64; index++)
        {
            var operand = index;
            var next = new Specification<int>(value => visit(operand));
            chain = useAnd ? chain.And(next) : chain.Or(next);
        }

        Assert.Equal(!useAnd, chain.IsSatisfiedBy(0));
        Assert.Equal(Enumerable.Range(0, 31), visited);
    }

    [Fact]
    public void JoiningChainsOfDifferentHeightsKeepsAllOperandsInOrder()
    {
        var visited = new List<int>();
        Func<int, bool> visit = index =>
        {
            visited.Add(index);
            return true;
        };
        var chain = new Specification<int>(value => visit(0));
        ISpecification<int> combined = chain;
        var random = new Random(17);
        const int operandCount = 1_000;
        var start = 1;
        while (start < operandCount)
        {
            var end = Math.Min(start + random.Next(1, 49), operandCount);
            var first = end - 1;
            ISpecification<int> segment = new Specification<int>(value => visit(first));
            for (var index = first - 1; index >= start; index--)
            {
                var operand = index;
                segment = new Specification<int>(value => visit(operand)).And(segment);
            }

            combined = combined.And(segment);
            start = end;
        }

        Assert.True(combined.IsSatisfiedBy(0));
        Assert.InRange(GetLogicalDepth(combined.Predicate.Body), 1, 20);
        Assert.Equal(Enumerable.Range(0, operandCount), visited);
    }

    [Fact]
    public void BalancingPreservesArgumentIsolationAndNegation()
    {
        var positive = new Specification<int>(value => value > 0);
        var writesArgument = new Specification<int>(value => int.TryParse("0", out value));
        ISpecification<int> chain = positive;
        for (var index = 0; index < 32; index++)
        {
            chain = chain.And(writesArgument).And(positive);
        }

        Assert.True(chain.AndNot(positive.Not()).IsSatisfiedBy(1));
        Assert.False(chain.OrNot(writesArgument).IsSatisfiedBy(0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RepeatedCompositionCompilesItsLeafOnceAndPreservesShortCircuiting(bool useAnd)
    {
        var evaluations = 0;
        Func<bool> evaluate = () => (++evaluations < 3) == useAnd;
        var reductions = 0;
        var parameter = Expression.Parameter(typeof(int), "input");
        var body = new CountingExpression(
            Expression.Invoke(Expression.Constant(evaluate)),
            () => reductions++);
        ISpecification<int> rule = new Specification<int>(Expression.Lambda<Func<int, bool>>(body, parameter));
        for (var index = 0; index < 8; index++)
        {
            rule = useAnd ? rule.And(rule) : rule.Or(rule);
        }

        var projection = rule.Project(value => value);
        var compiled = projection.CompilePredicate();

        Assert.Equal(1, reductions);
        Assert.Same(compiled, rule.ToFunc());
        Assert.Equal(!useAnd, compiled(0));
        Assert.Equal(3, evaluations);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void BatchCompositionCompilesARepeatedRuleOnce(bool useAnd, bool useDerivedRule)
    {
        const int ruleCount = 256;
        var evaluations = 0;
        Func<int, bool> evaluate = count => (++evaluations < count) == useAnd;
        var reductions = 0;
        var parameter = Expression.Parameter(typeof(int), "count");
        var body = new CountingExpression(
            Expression.Invoke(Expression.Constant(evaluate), parameter),
            () => reductions++);
        var predicate = Expression.Lambda<Func<int, bool>>(body, parameter);
        var rule = useDerivedRule ? new DerivedSpecification(predicate) : new Specification<int>(predicate);
        var rules = Enumerable.Repeat(rule, ruleCount);
        var composition = useAnd ? Specification<int>.AndAll(rules) : Specification<int>.OrAll(rules);

        var compiled = composition.ToFunc();

        Assert.Equal(1, reductions);
        Assert.Equal(!useAnd, compiled(1));
        Assert.Equal(1, evaluations);

        evaluations = 0;
        Assert.Equal(useAnd, compiled(ruleCount + 1));
        Assert.Equal(ruleCount, evaluations);
    }

    [Fact]
    public void ReusedCompositionKeepsOperandOrderAcrossDifferentBranches()
    {
        var visited = new List<int>();
        Func<int, bool> visit = index =>
        {
            visited.Add(index);
            return true;
        };
        var first = new Specification<int>(value => visit(1));
        var second = new Specification<int>(value => visit(2));
        var third = new Specification<int>(value => visit(3));
        var shared = first.And(second);

        var left = shared.And(third);
        var right = third.AndNot(shared.Not());
        var combined = left.And(right);

        Assert.True(combined.IsSatisfiedBy(0));
        Assert.Equal(new[] { 1, 2, 3, 3, 1, 2 }, visited);
    }

    [Fact]
    public void ReusedCompositionKeepsUnsharedRulesInline()
    {
        var reductions = 0;
        var parameter = Expression.Parameter(typeof(int), "input");
        var inline = new Specification<int>(Expression.Lambda<Func<int, bool>>(
            new CountingExpression(Expression.Constant(true), () => reductions++), parameter));
        _ = inline.ToFunc();
        var positive = new Specification<int>(value => value > 0);
        var shared = positive.And(positive);

        var compiled = shared.And(inline).And(shared).ToFunc();

        Assert.True(compiled(1));
        Assert.False(compiled(0));
        Assert.Equal(2, reductions);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void CompositionsReuseTheDelegateOfASharedGroup(bool repeatGroup, bool warmGroup)
    {
        var reductions = 0;
        var parameter = Expression.Parameter(typeof(int), "input");
        var counted = new Specification<int>(Expression.Lambda<Func<int, bool>>(
            new CountingExpression(Expression.Constant(true), () => reductions++), parameter));
        var positive = new Specification<int>(value => value > 0);
        var group = counted.And(positive);
        if (warmGroup)
        {
            _ = group.ToFunc();
        }

        for (var index = 0; index < 8; index++)
        {
            var minimum = index;
            ISpecification<int> other = new Specification<int>(value => value > minimum);
            if (repeatGroup)
            {
                other = other.AndNot(group);
            }

            var compiled = group.Or(other).ToFunc();
            Assert.True(compiled(1));
            Assert.False(compiled(0));
        }

        Assert.Equal(1, reductions);
        Assert.True(group.ToFunc()(1));
        Assert.Equal(1, reductions);
    }

    [Fact]
    public void ConcurrentReadersGetTheSamePredicateAndDelegate()
    {
        var positive = new Specification<int>(value => value > 0);
        var rule = positive.And(new Specification<int>(value => value < 10));
        var results = new (Expression<Func<int, bool>> Predicate, Func<int, bool> Delegate)[64];

        Parallel.For(0, results.Length, index => { results[index] = (rule.Predicate, rule.ToFunc()); });

        Assert.All(results, result =>
        {
            Assert.Same(results[0].Predicate, result.Predicate);
            Assert.Same(results[0].Delegate, result.Delegate);
        });
    }

    [Fact]
    public void RebindingTwoIndependentCompositionsPreservesSharedSubtrees()
    {
        static ISpecification<int> Repeat(ISpecification<int> rule)
        {
            for (var index = 0; index < 12; index++)
            {
                rule = rule.And(rule).Not().Not();
            }

            return rule;
        }

        var left = Repeat(new Specification<int>(value => value > 0));
        var right = Repeat(new Specification<int>(value => value < 10));
        Assert.NotSame(left.Predicate.Parameters[0], right.Predicate.Parameters[0]);

        var combined = left.And(right);
        var root = Assert.IsAssignableFrom<BinaryExpression>(combined.Predicate.Body);
        var outerNot = Assert.IsAssignableFrom<UnaryExpression>(root.Right);
        var innerNot = Assert.IsAssignableFrom<UnaryExpression>(outerNot.Operand);
        var rebound = Assert.IsAssignableFrom<BinaryExpression>(innerNot.Operand);

        Assert.Same(rebound.Left, rebound.Right);
        Assert.Same(left.Predicate.Parameters[0], combined.Predicate.Parameters[0]);
    }

    [Fact]
    public void ProjectCanCompileTheSelectorWithoutBuildingThePredicate()
    {
        ISpecification<int> rule = new Specification<int>(value => value > 0);
        for (var index = 0; index < 1_000; index++)
        {
            rule = rule.Not();
        }

        var projection = rule.Project(value => value + 1);

        Assert.Equal(42, projection.CompileSelector()(41));
        Assert.Throws<InvalidOperationException>(() => projection.Predicate);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExcessiveMixedOrNegatedNestingReportsAnError(bool alternate)
    {
        var leaf = new Specification<int>(value => value > 0);
        ISpecification<int> chain = leaf;
        for (var index = 0; index < 1_000; index++)
        {
            chain = alternate
                ? (index % 2 == 0 ? chain.And(leaf) : chain.Or(leaf))
                : chain.Not();
        }

        var error = Assert.Throws<InvalidOperationException>(() => chain.ToFunc());
        Assert.Contains("maximum composition depth", error.Message);
        Assert.Throws<InvalidOperationException>(() => chain.Predicate);
    }

    private static int GetLogicalDepth(Expression expression) =>
        expression is BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.OrElse } binary
            ? Math.Max(GetLogicalDepth(binary.Left), GetLogicalDepth(binary.Right)) + 1
            : 0;

    private sealed class DerivedSpecification(Expression<Func<int, bool>> predicate) : Specification<int>(predicate);

    private sealed class AdaptedSpecification(Func<Expression<Func<int, bool>>> getPredicate)
        : Specification<int>(_ => false), ISpecification<int>
    {
        Expression<Func<int, bool>> ISpecification<int>.Predicate => getPredicate();
    }

    private sealed class VisitCounter(Func<bool> next)
    {
        public bool Next => next();
    }

    private sealed class CountingExpression(Expression body, Action onReduce) : Expression
    {
        public override ExpressionType NodeType => ExpressionType.Extension;
        public override Type Type => body.Type;
        public override bool CanReduce => true;

        public override Expression Reduce()
        {
            onReduce();
            return body;
        }
    }
}
