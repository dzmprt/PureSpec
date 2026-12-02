using System.Linq.Expressions;
using System.Runtime.CompilerServices;

namespace PureSpec;

internal static class ExpressionCompilationCache<TEntity, TResult>
{
    private static readonly ConditionalWeakTable<Expression<Func<TEntity, TResult>>, Entry> Entries = new();

    public static Entry Get(Expression<Func<TEntity, TResult>> expression) =>
        Entries.GetValue(expression, static key => new Entry(key));

    internal sealed class Entry
    {
        private readonly Expression<Func<TEntity, TResult>> _original;
        private readonly Lazy<Expression<Func<TEntity, TResult>>>? _rewritten;
        private readonly Lazy<Func<TEntity, TResult>> _compiled;

        public Entry(Expression<Func<TEntity, TResult>> expression)
        {
            _original = expression;
            if (!SpecificationExpressionBuilder.IsSimple(expression.Body))
            {
                _rewritten = new(() => SharedExpressionCompiler.Rewrite(expression));
            }

            _compiled = new(() => Rewritten.Compile());
        }

        public Expression<Func<TEntity, TResult>> Rewritten => _rewritten?.Value ?? _original;
        public Lazy<Func<TEntity, TResult>> Compilation => _compiled;
        public Func<TEntity, TResult> Compiled => _compiled.Value;
    }
}
