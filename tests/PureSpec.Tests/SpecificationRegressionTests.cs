using System.Linq.Expressions;

namespace PureSpec.Tests;

public sealed class SpecificationRegressionTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void CompilingAnImportedPredicateKeepsSharedOperatorsCompact(bool logical, bool compose, bool wrapInCall)
    {
        const int depth = 16;
        var predicate = CreateSharedPredicate(depth, logical);
        if (wrapInCall)
        {
            predicate = predicate.Update(CallIdentity(predicate.Body), predicate.Parameters);
        }

        var imported = new Specification<int>(predicate);
        var rule = compose ? imported.And(new Specification<int>(value => value < 10)) : imported;
        var before = GC.GetAllocatedBytesForCurrentThread();

        var compiled = rule.ToFunc();

        // The expanded tree allocates several megabytes during compilation.
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
        Assert.Same(predicate, imported.Predicate);
        Assert.True(compiled(1));
        Assert.False(compiled(0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompilingAnImportedPredicateKeepsSharedConstructorArgumentsCompact(bool project)
    {
        var predicate = CreateSharedPredicate(depth: 16, logical: true);
        var constructor = typeof(BooleanBox).GetConstructor([typeof(bool)])!;
        var box = Expression.New(constructor, predicate.Body);
        var body = Expression.Property(box, nameof(BooleanBox.Value));
        var wrapped = predicate.Update(body, predicate.Parameters);
        var before = GC.GetAllocatedBytesForCurrentThread();

        var compiled = project
            ? new SpecificationProjection<int, int>(wrapped, value => value).CompilePredicate()
            : new Specification<int>(wrapped).ToFunc();

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
        Assert.True(compiled(1));
        Assert.False(compiled(0));
    }

    [Fact]
    public void CompilingASelectorKeepsSharedMemberAssignmentsCompact()
    {
        const int depth = 16;
        var predicate = CreateSharedPredicate(depth, logical: false);
        var shared = ((BinaryExpression)predicate.Body).Left;
        var creation = Expression.New(typeof(IntegerBox));
        var initializer = Expression.MemberInit(creation,
            Expression.Bind(typeof(IntegerBox).GetProperty(nameof(IntegerBox.First))!, shared),
            Expression.Bind(typeof(IntegerBox).GetProperty(nameof(IntegerBox.Second))!, shared));
        var selector = Expression.Lambda<Func<int, IntegerBox[]>>(
            Expression.NewArrayInit(typeof(IntegerBox), initializer, initializer, creation, creation), predicate.Parameters);
        var projection = new Specification<int>(_ => true).Project(selector);
        var before = GC.GetAllocatedBytesForCurrentThread();

        var compiled = projection.CompileSelector();

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
        var boxes = compiled(1);
        Assert.All(boxes[..2], box =>
        {
            Assert.Equal(1 << depth, box.First);
            Assert.Equal(1 << depth, box.Second);
        });
        Assert.NotSame(boxes[0], boxes[1]);
        Assert.NotSame(boxes[2], boxes[3]);
    }

    [Fact]
    public void CompilingASharedPredicateWithAnArrayInTheOtherBranchStaysCompact()
    {
        var predicate = CreateSharedPredicate(depth: 16, logical: false);
        var contains = Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), [typeof(int)],
            Expression.NewArrayInit(typeof(int), Expression.Constant(1), Expression.Constant(2)),
            predicate.Parameters[0]);
        var specification = new Specification<int>(
            predicate.Update(Expression.AndAlso(predicate.Body, contains), predicate.Parameters));
        var before = GC.GetAllocatedBytesForCurrentThread();

        var compiled = specification.ToFunc();

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
        Assert.True(compiled(1));
        Assert.False(compiled(2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadOnlyNestedLambdasKeepSharedSiblingsCompact(bool capturesInput)
    {
        Expression<Func<int, bool>> sibling = capturesInput
            ? value => new[] { 1, 2, 3 }.Any(item => item == value)
            : value => new[] { value, 0 }.Any(item => item == 1);
        var input = sibling.Parameters[0];
        Expression shared = input;
        const int depth = 16;
        for (var index = 0; index < depth; index++)
        {
            shared = Expression.Add(shared, shared);
        }

        var body = Expression.AndAlso(Expression.Equal(shared, Expression.Constant(1 << depth)), sibling.Body);
        var rule = new Specification<int>(sibling.Update(body, sibling.Parameters));
        var before = GC.GetAllocatedBytesForCurrentThread();

        var compiled = rule.ToFunc();

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
        Assert.True(compiled(1));
        Assert.False(compiled(0));
    }

    [Fact]
    public void CompilingAPredicateKeepsSharedNodesInsideAClosedLambdaCompact()
    {
        var inner = CreateSharedPredicate(depth: 16, logical: false);
        var input = Expression.Parameter(typeof(int), "input");
        var any = Expression.Call(typeof(Enumerable), nameof(Enumerable.Any), [typeof(int)],
            Expression.NewArrayInit(typeof(int), input), inner);
        var rule = new Specification<int>(Expression.Lambda<Func<int, bool>>(any, input));
        var before = GC.GetAllocatedBytesForCurrentThread();

        var compiled = rule.ToFunc();

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
        Assert.True(compiled(1));
        Assert.False(compiled(0));
    }

    [Fact]
    public void CompilingASmallClosedLambdaAvoidsOutliningItsSharedNodes()
    {
        var inner = CreateSharedPredicate(depth: 5, logical: false);
        var input = Expression.Parameter(typeof(int), "input");
        var any = Expression.Call(typeof(Enumerable), nameof(Enumerable.Any), [typeof(int)],
            Expression.NewArrayInit(typeof(int), input), inner);
        var predicate = Expression.Lambda<Func<int, bool>>(any, input);
        var baselineBefore = GC.GetAllocatedBytesForCurrentThread();
        var baseline = predicate.Compile();
        var baselineBytes = GC.GetAllocatedBytesForCurrentThread() - baselineBefore;
        var rule = new Specification<int>(predicate);
        var before = GC.GetAllocatedBytesForCurrentThread();

        var compiled = rule.ToFunc();

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, baselineBytes + 12_000);
        Assert.Equal(baseline(1), compiled(1));
        Assert.Equal(baseline(0), compiled(0));
    }

    [Fact]
    public void CompilingASelectorKeepsSharedCollectionElementsCompact()
    {
        const int depth = 16;
        var predicate = CreateSharedPredicate(depth, logical: false);
        var shared = ((BinaryExpression)predicate.Body).Left;
        var list = Expression.ListInit(Expression.New(typeof(List<int>)), shared, shared);
        var selector = Expression.Lambda<Func<int, List<int>>>(list, predicate.Parameters);
        var projection = new Specification<int>(_ => true).Project(selector);
        var before = GC.GetAllocatedBytesForCurrentThread();

        var compiled = projection.CompileSelector();

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
        Assert.Equal(new[] { 1 << depth, 1 << depth }, compiled(1));
    }

    [Fact]
    public void CompilingASelectorKeepsSharedMemberCollectionElementsCompact()
    {
        const int depth = 16;
        var predicate = CreateSharedPredicate(depth, logical: false);
        var shared = ((BinaryExpression)predicate.Body).Left;
        var add = typeof(List<int>).GetMethod(nameof(List<int>.Add))!;
        var binding = Expression.ListBind(typeof(IntegerCollection).GetProperty(nameof(IntegerCollection.Items))!,
            Expression.ElementInit(add, Expression.Constant(1)),
            Expression.ElementInit(add, shared),
            Expression.ElementInit(add, shared),
            Expression.ElementInit(add, Expression.Constant(2)));
        var selector = Expression.Lambda<Func<int, IntegerCollection>>(
            Expression.MemberInit(Expression.New(typeof(IntegerCollection)), binding), predicate.Parameters);
        var projection = new Specification<int>(_ => true).Project(selector);
        var before = GC.GetAllocatedBytesForCurrentThread();

        var compiled = projection.CompileSelector();

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
        Assert.Equal(new[] { 1, 1 << depth, 1 << depth, 2 }, compiled(1).Items);
    }

    [Fact]
    public void CompilingASelectorKeepsSharedIndexerArgumentsCompact()
    {
        const int depth = 16;
        var predicate = CreateSharedPredicate(depth, logical: false);
        var shared = ((BinaryExpression)predicate.Body).Left;
        var values = new Dictionary<int, int> { [1 << depth] = 123 };
        var index = Expression.MakeIndex(Expression.Constant(values), values.GetType().GetProperty("Item"), [shared]);
        var selector = Expression.Lambda<Func<int, int>>(index, predicate.Parameters);
        var projection = new Specification<int>(_ => true).Project(selector);
        var before = GC.GetAllocatedBytesForCurrentThread();

        var compiled = projection.CompileSelector();

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
        Assert.Equal(123, compiled(1));
    }

    [Fact]
    public void SharedIndexersPreserveTheStorageOfAMutableStructReceiver()
    {
        var input = Expression.Parameter(typeof(IndexCounter[]), "counters");
        var receiver = Expression.ArrayIndex(input, Expression.Constant(0));
        var index = Expression.MakeIndex(receiver, typeof(IndexCounter).GetProperty("Item"), [Expression.Constant(0)]);
        var selector = Expression.Lambda<Func<IndexCounter[], int>>(Expression.Add(index, index), input);
        var compiled = new Specification<IndexCounter[]>(_ => true).Project(selector).CompileSelector();
        var counters = new IndexCounter[1];

        Assert.Equal(3, compiled(counters));
        Assert.Equal(2, counters[0].Reads);
    }

    [Fact]
    public void CompilingASelectorKeepsSharedInvocationArgumentsCompact()
    {
        const int depth = 16;
        var predicate = CreateSharedPredicate(depth, logical: false);
        var shared = ((BinaryExpression)predicate.Body).Left;
        Func<int, int, int> add = (left, right) => left + right;
        var invoke = Expression.Invoke(Expression.Constant(add), shared, shared);
        var selector = Expression.Lambda<Func<int, int>>(invoke, predicate.Parameters);
        var projection = new Specification<int>(_ => true).Project(selector);
        var before = GC.GetAllocatedBytesForCurrentThread();

        var compiled = projection.CompileSelector();

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
        Assert.Equal(1 << (depth + 1), compiled(1));
    }

    [Fact]
    public void SharedInvocationsPreserveWritesThroughByRefArguments()
    {
        var input = Expression.Parameter(typeof(int), "input");
        IncrementInput increment = (ref int value) => ++value > 0;
        var shared = Expression.Invoke(Expression.Constant(increment), input);
        var body = Expression.AndAlso(Expression.AndAlso(shared, shared),
            Expression.Equal(input, Expression.Constant(2)));
        var predicate = Expression.Lambda<Func<int, bool>>(body, input);

        Assert.True(new Specification<int>(predicate).IsSatisfiedBy(0));
    }

    [Fact]
    public void DifferentCompositionsReuseACompiledRuleWithSharedSubexpressions()
    {
        var predicate = CreateSharedPredicate(depth: 16, logical: true);
        var shared = new Specification<int>(predicate);
        _ = shared.ToFunc();
        var before = GC.GetAllocatedBytesForCurrentThread();

        for (var index = 0; index < 32; index++)
        {
            var minimum = index;
            var composed = shared.And(new Specification<int>(value => value > minimum));
            Assert.False(composed.ToFunc()(0));
        }

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 1_000_000);
        Assert.Same(predicate, shared.Predicate);
    }

    [Fact]
    public void ImportedSharedConstructorsPreserveWritesToThePredicateArgument()
    {
        var input = Expression.Parameter(typeof(int), "input");
        var constructor = typeof(IncrementingBox).GetConstructor([typeof(int).MakeByRefType()])!;
        var box = Expression.New(constructor, input);
        var read = Expression.Property(box, nameof(IncrementingBox.Value));
        var inputWasIncrementedTwice = Expression.Equal(input, Expression.Constant(2));
        var body = Expression.AndAlso(Expression.AndAlso(read, read), inputWasIncrementedTwice);
        var predicate = Expression.Lambda<Func<int, bool>>(body, input);

        Assert.True(new Specification<int>(predicate).IsSatisfiedBy(0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ImportedSharedOperatorsStillEvaluateEachOccurrenceInOrder(bool wrapInCall)
    {
        var visited = new List<int>();
        Func<int, bool> visit = index =>
        {
            visited.Add(index);
            return visited.Count < 4;
        };
        var input = Expression.Parameter(typeof(int), "input");
        var invoke = Expression.Constant(visit);
        var pair = Expression.AndAlso(
            Expression.Invoke(invoke, Expression.Constant(1)),
            Expression.Invoke(invoke, Expression.Constant(2)));
        var body = Expression.AndAlso(Expression.AndAlso(pair, pair),
            Expression.Invoke(invoke, Expression.Constant(3)));
        var predicate = Expression.Lambda<Func<int, bool>>(wrapInCall ? CallIdentity(body) : body, input);

        Assert.False(new Specification<int>(predicate).IsSatisfiedBy(0));
        Assert.Equal(new[] { 1, 2, 1, 2 }, visited);
    }

    [Fact]
    public void OutliningCallArgumentsPreservesTheStorageOfAMutableStructReceiver()
    {
        var input = Expression.Parameter(typeof(Counter[]), "counters");
        var counter = Expression.ArrayIndex(input, Expression.Constant(0));
        var read = Expression.Call(typeof(SpecificationRegressionTests), nameof(CountersAreZero), null, counter, counter);
        var mutate = Expression.Call(counter, nameof(Counter.Increment), null);
        var predicate = Expression.Lambda<Func<Counter[], bool>>(Expression.AndAlso(read, mutate), input);
        var counters = new Counter[1];

        Assert.True(new Specification<Counter[]>(predicate).IsSatisfiedBy(counters));
        Assert.Equal(1, counters[0].Value);
    }

    [Fact]
    public void ImportedSharedOperatorsPreserveWritesToThePredicateArgument()
    {
        var input = Expression.Parameter(typeof(int), "input");
        var increment = Expression.PreIncrementAssign(input);
        var compare = Expression.LessThan(increment, Expression.Constant(10));
        var pair = Expression.AndAlso(compare, compare);
        var body = Expression.AndAlso(Expression.AndAlso(pair, pair), Expression.Equal(input, Expression.Constant(4)));
        var predicate = Expression.Lambda<Func<int, bool>>(body, input);

        Assert.True(new Specification<int>(predicate).IsSatisfiedBy(0));
    }

    [Fact]
    public void ImportedSharedOperatorsObserveChangesToAnArgumentCapturedByASibling()
    {
        Action? mutate = null;
        Func<Action, bool> capture = action =>
        {
            mutate = action;
            return true;
        };
        Func<bool> invokeMutation = () =>
        {
            mutate!();
            return true;
        };
        var input = Expression.Parameter(typeof(int), "input");
        var setMutation = Expression.Invoke(Expression.Constant(capture),
            Expression.Lambda<Action>(Expression.PreIncrementAssign(input)));
        var shared = Expression.AndAlso(Expression.Invoke(Expression.Constant(invokeMutation)),
            Expression.GreaterThan(input, Expression.Constant(0)));
        var body = Expression.AndAlso(setMutation, Expression.AndAlso(shared, shared));
        var predicate = Expression.Lambda<Func<int, bool>>(body, input);

        Assert.True(new Specification<int>(predicate).IsSatisfiedBy(0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RebindingAnImportedPredicatePreservesSharedExpressionNodes(bool logical)
    {
        const int depth = 14;
        var predicate = CreateSharedPredicate(depth, logical);
        var imported = new Specification<int>(predicate);
        var composed = imported.And(new Specification<int>(value => value < 10)).Predicate;
        var rebound = ((BinaryExpression)composed.Body).Left;
        if (!logical)
        {
            rebound = ((BinaryExpression)rebound).Left;
        }

        for (var index = 0; index < depth; index++)
        {
            var binary = Assert.IsAssignableFrom<BinaryExpression>(rebound);
            Assert.Same(binary.Left, binary.Right);
            rebound = binary.Left;
        }

        var reboundInput = logical ? ((BinaryExpression)rebound).Left : rebound;
        Assert.NotSame(predicate.Parameters[0], reboundInput);
        Assert.Same(composed.Parameters[0], reboundInput);
    }

    [Theory]
    [InlineData(nameof(Specification<int>.And), true, true)]
    [InlineData(nameof(Specification<int>.Or), false, true)]
    [InlineData(nameof(Specification<int>.AndNot), true, false)]
    [InlineData(nameof(Specification<int>.OrNot), false, false)]
    public void CompositionPassesTheOriginalArgumentToTheRightPredicate(
        string operation,
        bool leftResult,
        bool expected)
    {
        const int input = 1;
        var left = new Specification<int>(value => int.TryParse("0", out value) == leftResult);
        var right = new Specification<int>(value => value > 0);

        Assert.Equal(leftResult, left.IsSatisfiedBy(input));
        Assert.True(right.IsSatisfiedBy(input));

        var composed = operation switch
        {
            nameof(Specification<int>.And) => left.And(right),
            nameof(Specification<int>.Or) => left.Or(right),
            nameof(Specification<int>.AndNot) => left.AndNot(right),
            nameof(Specification<int>.OrNot) => left.OrNot(right),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };

        Assert.Equal(expected, composed.IsSatisfiedBy(input));
    }

    [Fact]
    public void NotPreservesTheOriginalParameterType()
    {
        var parameter = Expression.Parameter(typeof(object), "value");
        var body = Expression.Block(
            Expression.Assign(parameter, Expression.Constant(new object())),
            Expression.Constant(true));
        var predicate = Expression.Lambda<Func<string, bool>>(body, parameter);
        var specification = new Specification<string>(predicate);

        Assert.True(specification.IsSatisfiedBy("input"));
        Assert.False(specification.Not().IsSatisfiedBy("input"));
    }

    [Theory]
    [InlineData(2, false, true)]
    [InlineData(3, true, true)]
    [InlineData(-3, false, true)]
    [InlineData(-2, false, false)]
    public void NegatedBinaryOperationsCanFollowAnotherComposition(
        int input,
        bool expectedAndNot,
        bool expectedOrNot)
    {
        var positive = new Specification<int>(value => value > 0);
        var belowTen = new Specification<int>(value => value < 10);
        var even = new Specification<int>(value => value % 2 == 0);
        ISpecification<int> composed = positive.And(belowTen);

        Assert.Equal(expectedAndNot, composed.AndNot(even).IsSatisfiedBy(input));
        Assert.Equal(expectedOrNot, composed.OrNot(even).IsSatisfiedBy(input));
    }

    [Fact]
    public void AppendingRulesReusesTheLeftTreeAndIsolatesChangesToTheArgument()
    {
        var positive = new Specification<int>(value => value > 0);
        var composed = positive.And(positive);
        var writesArgument = new Specification<int>(value => int.TryParse("0", out value));

        var extended = composed.And(writesArgument).And(positive);
        var outerBody = Assert.IsAssignableFrom<BinaryExpression>(extended.Predicate.Body);
        var innerBody = Assert.IsAssignableFrom<BinaryExpression>(outerBody.Left);

        Assert.Same(composed.Predicate.Parameters[0], extended.Predicate.Parameters[0]);
        Assert.Same(composed.Predicate.Body, innerBody.Left);
        Assert.True(extended.IsSatisfiedBy(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PrependingARuleReusesTheRightTreeAndIsolatesChangesToTheArgument(bool composePrefix)
    {
        var positive = new Specification<int>(value => value > 0);
        var composed = positive.And(positive).And(positive);
        var writesArgument = new Specification<int>(value => int.TryParse("0", out value));
        var prefix = composePrefix ? writesArgument.And(positive) : writesArgument;

        var combined = prefix.And(composed);
        var body = Assert.IsAssignableFrom<BinaryExpression>(combined.Predicate.Body);

        Assert.Same(composed.Predicate.Parameters[0], combined.Predicate.Parameters[0]);
        Assert.Same(composed.Predicate.Body, body.Right);
        Assert.True(combined.IsSatisfiedBy(1));
        Assert.False(combined.IsSatisfiedBy(0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompositionPreservesTheOtherRulesNestedLambdaParameter(bool prepend)
    {
        var positive = new Specification<int>(value => value > 0);
        var composed = positive.And(positive);
        var nestedParameter = composed.Predicate.Parameters[0];
        var input = Expression.Parameter(typeof(int), "input");
        var nestedPredicate = Expression.Lambda<Func<int, bool>>(
            Expression.GreaterThan(input, nestedParameter), nestedParameter);
        var any = Expression.Call(typeof(Queryable), nameof(Queryable.Any), [typeof(int)],
            Expression.Constant(new[] { 0 }.AsQueryable()), Expression.Quote(nestedPredicate));
        var right = new Specification<int>(Expression.Lambda<Func<int, bool>>(any, input));

        var extended = prepend ? right.And(composed) : composed.And(right);

        Assert.NotSame(nestedParameter, extended.Predicate.Parameters[0]);
        Assert.True(extended.IsSatisfiedBy(1));
    }

    [Fact]
    public void CompositionPreservesShortCircuiting()
    {
        var positive = new Specification<int>(value => value > 0);
        var composed = positive.And(positive);
        var throwing = new Specification<int>(value => ThrowIfEvaluated());

        Assert.False(composed.And(throwing).IsSatisfiedBy(0));
        Assert.False(composed.AndNot(throwing).IsSatisfiedBy(0));
        Assert.True(composed.Or(throwing).IsSatisfiedBy(1));
        Assert.True(composed.OrNot(throwing).IsSatisfiedBy(1));

        var composedThrowing = throwing.And(throwing);
        Assert.False(positive.And(composedThrowing).IsSatisfiedBy(0));
        Assert.False(positive.AndNot(composedThrowing).IsSatisfiedBy(0));
        Assert.True(positive.Or(composedThrowing).IsSatisfiedBy(1));
        Assert.True(positive.OrNot(composedThrowing).IsSatisfiedBy(1));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompiledSelectorEvaluatesEachOccurrenceOfASharedSubtreeInOrder(bool fromSpecification)
    {
        var visited = new List<int>();
        Func<int, int, int> evaluate = (input, offset) =>
        {
            visited.Add(offset);
            return input + offset;
        };
        var parameter = Expression.Parameter(typeof(int), "input");
        var callback = Expression.Constant(evaluate);
        var shared = Expression.Add(
            Expression.Invoke(callback, parameter, Expression.Constant(1)),
            Expression.Invoke(callback, parameter, Expression.Constant(2)));
        var selector = Expression.Lambda<Func<int, int>>(Expression.Add(shared, shared), parameter);
        var projection = fromSpecification
            ? new Specification<int>(_ => true).Project(selector)
            : new SpecificationProjection<int, int>(_ => true, selector);

        var compiled = projection.CompileSelector();

        Assert.Same(selector, projection.Selector);
        Assert.Same(compiled, projection.CompileSelector());
        Assert.Equal(46, compiled(10));
        Assert.Equal(new[] { 1, 2, 1, 2 }, visited);
    }

    private static Expression<Func<int, bool>> CreateSharedPredicate(int depth, bool logical)
    {
        var input = Expression.Parameter(typeof(int), "input");
        Expression body = logical ? Expression.GreaterThan(input, Expression.Constant(0)) : input;
        for (var index = 0; index < depth; index++)
        {
            body = logical ? Expression.AndAlso(body, body) : Expression.Add(body, body);
        }

        var result = logical ? body : Expression.Equal(body, Expression.Constant(1 << depth));
        return Expression.Lambda<Func<int, bool>>(result, input);
    }

    private static MethodCallExpression CallIdentity(Expression value) =>
        Expression.Call(typeof(SpecificationRegressionTests), nameof(Identity), null, value);

    private static bool Identity(bool value) => value;

    private static bool CountersAreZero(Counter first, Counter second) => first.Value == 0 && second.Value == 0;

    private sealed record BooleanBox(bool Value);

    private sealed class IntegerCollection
    {
        public List<int> Items { get; } = new();
    }

    private struct IndexCounter
    {
        public int Reads;

        public int this[int offset] => ++Reads + offset;
    }

    private delegate bool IncrementInput(ref int value);

    private sealed class IntegerBox
    {
        public int First { get; set; }
        public int Second { get; set; }
    }

    private sealed class IncrementingBox
    {
        public IncrementingBox(ref int value) => value++;

        public bool Value => true;
    }

    private struct Counter
    {
        public int Value;

        public bool Increment() => ++Value == 1;
    }

    private static bool ThrowIfEvaluated() => throw new InvalidOperationException();
}
