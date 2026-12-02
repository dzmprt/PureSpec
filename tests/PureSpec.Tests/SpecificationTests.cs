using System.Linq.Expressions;

namespace PureSpec.Tests;

public sealed class SpecificationTests
{
    private sealed record Item(int Value, string Name);
    private sealed class PositiveSpecification() : Specification<Item>(item => item.Value > 0);

    private sealed class SpecificationWithInterfacePredicate() : Specification<Item>(item => item.Value > 0), ISpecification<Item>
    {
        Expression<Func<Item, bool>> ISpecification<Item>.Predicate { get; } = item => item.Value < 0;
    }

    private sealed class SpecificationWithInterfaceDelegate() : Specification<Item>(item => item.Value > 0), ISpecification<Item>
    {
        Func<Item, bool> ISpecification<Item>.ToFunc() => item => item.Value < 0;
    }

    [Fact]
    public void ConstructorAndEvaluationUsePredicate()
    {
        var specification = new PureSpec.Specification<Item>(item => item.Value > 1);

        Assert.True(specification.IsSatisfiedBy(new Item(2, "two")));
        Assert.False(specification.IsSatisfiedBy(new Item(1, "one")));
        Assert.Same(specification.ToFunc(), specification.ToFunc());
    }

    [Fact]
    public void ConstructorRejectsNullPredicate()
    {
        Assert.Throws<ArgumentNullException>(() => new PureSpec.Specification<Item>(null!));
    }

    [Fact]
    public void LogicalOperationsComposePredicates()
    {
        var positive = new PureSpec.Specification<Item>(item => item.Value > 0);
        var named = new PureSpec.Specification<Item>(item => item.Name == "ok");
        var item = new Item(1, "ok");
        var nestedLambda = new PureSpec.Specification<Item>(item => new[] { item.Value }.Any(value => value == item.Value));

        Assert.True(positive.And(named).IsSatisfiedBy(item));
        Assert.False(positive.And(named).IsSatisfiedBy(new Item(1, "no")));
        Assert.True(positive.Or(named).IsSatisfiedBy(new Item(-1, "ok")));
        Assert.True(positive.OrNot(named).IsSatisfiedBy(new Item(-1, "no")));
        Assert.False(positive.Not().IsSatisfiedBy(item));
        Assert.True(positive.AndNot(named).IsSatisfiedBy(new Item(1, "no")));
        Assert.True(nestedLambda.And(positive).IsSatisfiedBy(item));
    }

    [Fact]
    public void LogicalOperationsRejectNullOtherSpecification()
    {
        var specification = new PureSpec.Specification<Item>(item => item.Value > 0);

        Assert.Throws<ArgumentNullException>(() => specification.And(null!));
        Assert.Throws<ArgumentNullException>(() => specification.Or(null!));
        Assert.Throws<ArgumentNullException>(() => specification.AndNot(null!));
        Assert.Throws<ArgumentNullException>(() => specification.OrNot(null!));
    }

    [Fact]
    public void ProjectCreatesCompiledPredicateAndSelector()
    {
        var specification = new PureSpec.Specification<Item>(item => item.Value > 0)
            .Project(item => item.Name);

        Assert.True(specification.CompilePredicate()(new Item(1, "ok")));
        Assert.Equal("ok", specification.CompileSelector()(new Item(1, "ok")));
        Assert.Equal("Name", ((MemberExpression)specification.Selector.Body).Member.Name);
    }

    [Fact]
    public void ProjectionsReuseTheDelegateForTheSameSelectorExpression()
    {
        Expression<Func<Item, string>> selector = item => item.Name;
        var first = new PositiveSpecification().Project(selector);
        var second = new SpecificationProjection<Item, string>(item => item.Value < 0, selector);
        Expression<Func<Item, string>> differentSelector = item => item.Name;
        var third = new PositiveSpecification().Project(differentSelector);

        Assert.Same(first.CompileSelector(), second.CompileSelector());
        Assert.NotSame(first.CompileSelector(), third.CompileSelector());
        Assert.Equal("name", second.CompileSelector()(new Item(-1, "name")));
    }

    [Fact]
    public void SpecificationsAndProjectionsShareTheSamePredicateDelegate()
    {
        var limit = 1;
        Expression<Func<int, bool>> predicate = value => value > limit;
        var first = new Specification<int>(predicate);
        var second = new Specification<int>(predicate);
        var projection = new SpecificationProjection<int, int>(predicate, value => value);

        var compiled = projection.CompilePredicate();

        Assert.Same(compiled, first.ToFunc());
        Assert.Same(compiled, second.ToFunc());
        Assert.True(compiled(2));
        limit = 3;
        Assert.False(compiled(2));
    }

    [Fact]
    public void ProjectionsReuseTheCompiledPredicateOfADerivedSpecification()
    {
        var rule = new PositiveSpecification();
        var fromProject = rule.Project(item => item.Name);
        var fromConstructor = new SpecificationProjection<Item, string>(rule, item => item.Name);

        Assert.Same(rule.ToFunc(), fromProject.CompilePredicate());
        Assert.Same(rule.ToFunc(), fromConstructor.CompilePredicate());
    }

    [Fact]
    public void ProjectionsPreserveAnExplicitlyImplementedPredicate()
    {
        var rule = new SpecificationWithInterfacePredicate();
        var negative = new Item(-1, "negative");
        var fromProject = rule.Project(item => item.Name);
        var fromConstructor = new SpecificationProjection<Item, string>(rule, item => item.Name);

        Assert.Same(((ISpecification<Item>)rule).Predicate, fromProject.Predicate);
        Assert.True(fromProject.CompilePredicate()(negative));
        Assert.True(fromConstructor.CompilePredicate()(negative));
        Assert.False(rule.IsSatisfiedBy(negative));
    }

    [Fact]
    public void CompositionUsesTheExplicitInterfacePredicateForEitherOperand()
    {
        ISpecification<Item> rule = new SpecificationWithInterfacePredicate();
        var alwaysTrue = new Specification<Item>(_ => true);
        var alwaysFalse = new Specification<Item>(_ => false);
        var negative = new Item(-1, "negative");
        var positive = new Item(1, "positive");

        var compositions = new (ISpecification<Item> Rule, bool MatchesNegative)[]
        {
            (rule.And(alwaysTrue), true),
            (alwaysTrue.And(rule), true),
            (rule.Or(alwaysFalse), true),
            (alwaysFalse.Or(rule), true),
            (rule.AndNot(alwaysFalse), true),
            (alwaysTrue.AndNot(rule), false),
            (rule.OrNot(alwaysTrue), true),
            (alwaysFalse.OrNot(rule), false),
            (rule.Not(), false),
            (Specification<Item>.AndAll([alwaysTrue, rule]), true),
            (Specification<Item>.OrAll([alwaysFalse, rule]), true)
        };

        foreach (var (composition, matchesNegative) in compositions)
        {
            var predicate = composition.Predicate.Compile();
            Assert.Equal(matchesNegative, composition.IsSatisfiedBy(negative));
            Assert.Equal(!matchesNegative, composition.IsSatisfiedBy(positive));
            Assert.Equal(matchesNegative, predicate(negative));
            Assert.Equal(!matchesNegative, predicate(positive));
        }
    }

    [Fact]
    public void SingleItemBatchUsesThePredicateWhenTheRuleImplementsToFuncExplicitly()
    {
        ISpecification<Item> rule = new SpecificationWithInterfaceDelegate();
        ISpecification<Item> conjunction = Specification<Item>.AndAll([rule]);
        ISpecification<Item> disjunction = Specification<Item>.OrAll([rule]);
        var positive = new Item(1, "positive");

        Assert.False(rule.ToFunc()(positive));
        Assert.True(conjunction.ToFunc()(positive));
        Assert.True(disjunction.ToFunc()(positive));
    }

    [Fact]
    public void ProjectRejectsNullArguments()
    {
        var specification = new PureSpec.Specification<Item>(item => item.Value > 0);
        ISpecification<Item> specNull = null!;
        Assert.Throws<ArgumentNullException>(() => specification.Project<string>(null!));

        Assert.Throws<ArgumentNullException>(() => new SpecificationProjection<Item, string>(specNull, item => item.Name));
        Assert.Throws<ArgumentNullException>(() => new SpecificationProjection<Item, string>(specification, null!));
    }
}
