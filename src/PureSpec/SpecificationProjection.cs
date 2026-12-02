using System.Linq.Expressions;

namespace PureSpec;

/// <summary>
/// Combines a specification with a result projection.
/// </summary>
/// <typeparam name="TEntity">The entity type.</typeparam>
/// <typeparam name="TResult">The projected result type.</typeparam>
public class SpecificationProjection<TEntity, TResult> : ISpecificationProjection<TEntity, TResult>
{
    private readonly Specification<TEntity>? _specification;
    private readonly Expression<Func<TEntity, bool>>? _predicate;

    /// <summary>
    /// Gets the expression that selects the result.
    /// </summary>
    public Expression<Func<TEntity, TResult>> Selector { get; }

    /// <summary>
    /// Gets the expression that filters entities.
    /// </summary>
    public Expression<Func<TEntity, bool>> Predicate => _specification?.Predicate ?? _predicate!;

    private Func<TEntity, bool>? _compiledPredicate;

    /// <summary>
    /// Gets the compiled filtering delegate.
    /// </summary>
    /// <returns>A delegate that evaluates the filter.</returns>
    public Func<TEntity, bool> CompilePredicate() => _specification?.ToFunc()
        ?? Volatile.Read(ref _compiledPredicate) ?? CachePredicate();

    private Func<TEntity, TResult>? _compiledSelector;

    /// <summary>
    /// Gets the compiled projection delegate.
    /// </summary>
    /// <returns>A delegate that creates the projected result.</returns>
    public Func<TEntity, TResult> CompileSelector() =>
        Volatile.Read(ref _compiledSelector) ?? CacheSelector();

    private Func<TEntity, bool> CachePredicate()
    {
        var compiled = ExpressionCompilationCache<TEntity, bool>.Get(_predicate!).Compiled;
        Volatile.Write(ref _compiledPredicate, compiled);
        return compiled;
    }

    private Func<TEntity, TResult> CacheSelector()
    {
        var compiled = ExpressionCompilationCache<TEntity, TResult>.Get(Selector).Compiled;
        Volatile.Write(ref _compiledSelector, compiled);
        return compiled;
    }

    /// <summary>
    /// Initializes a specification projection.
    /// </summary>
    /// <param name="specification">The specification that provides the filter.</param>
    /// <param name="selector">The expression that selects the result.</param>
    public SpecificationProjection(
        ISpecification<TEntity> specification,
        Expression<Func<TEntity, TResult>> selector)
    {
        ArgumentNullException.ThrowIfNull(specification, nameof(specification));
        ArgumentNullException.ThrowIfNull(selector, nameof(selector));

        Selector = selector;
        if (specification.GetType() == typeof(Specification<TEntity>))
        {
            _specification = (Specification<TEntity>)specification;
        }
        else
        {
            var predicate = specification.Predicate;
            // A derived class can supply a different predicate through ISpecification.
            if (specification is Specification<TEntity> native && ReferenceEquals(native.Predicate, predicate))
            {
                _specification = native;
            }
            else
            {
                _predicate = predicate;
            }
        }

    }

    /// <summary>
    /// Initializes a specification projection.
    /// </summary>
    /// <param name="predicate">Expression that filters entities.</param>
    /// <param name="selector">The expression that selects the result.</param>
    public SpecificationProjection(
        Expression<Func<TEntity, bool>> predicate,
        Expression<Func<TEntity, TResult>> selector)
    {
        ArgumentNullException.ThrowIfNull(predicate, nameof(predicate));
        ArgumentNullException.ThrowIfNull(selector, nameof(selector));

        Selector = selector;
        _predicate = predicate;
    }
}
