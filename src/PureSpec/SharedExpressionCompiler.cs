using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace PureSpec;

internal sealed class SharedExpressionCompiler(
    ParameterExpression parameter, HashSet<ParameterExpression>? scope = null) : ExpressionVisitor
{
    private const int NestedOutlineNodeBudget = 2_048;
    private readonly HashSet<Expression> _visited = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<Expression> _shared = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Expression, bool> _canOutline = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Expression, Expression> _rewritten = new(ReferenceEqualityComparer.Instance);
    private NestedLambdaFinder? _lambdaFinder;
    private bool _hasNestedLambda;

    public static Expression<Func<TEntity, TResult>> Rewrite<TEntity, TResult>(
        Expression<Func<TEntity, TResult>> expression) =>
        expression.Update(RewriteBody(expression.Body, expression.Parameters[0]), expression.Parameters);

    private static Expression RewriteBody(Expression body, ParameterExpression parameter)
    {
        var branch = FindBranch(body);
        if (branch is null)
        {
            return body;
        }

        try
        {
            var compiler = new SharedExpressionCompiler(parameter);
            compiler.FindSharedNodes(branch);
            if (compiler._shared.Count != 0 && !compiler.CanOutline(body))
            {
                return body;
            }

            return compiler._shared.Count != 0 || compiler._hasNestedLambda ? compiler.Visit(body) : body;
        }
        catch (InsufficientExecutionStackException)
        {
            return body;
        }
    }

    // Skip the linear prefix where no two traversed paths can meet.
    private static Expression? FindBranch(Expression node)
    {
        while (CanTraverse(node))
        {
            if (node is BinaryExpression binary)
            {
                if (!CanTraverse(binary.Left))
                {
                    node = binary.Right;
                    continue;
                }

                if (!CanTraverse(binary.Right))
                {
                    node = binary.Left;
                    continue;
                }
            }
            else if (node is UnaryExpression unary)
            {
                node = unary.Operand;
                continue;
            }
            else if (node is MemberExpression member && CanRewriteReceiver(member.Expression))
            {
                node = member.Expression;
                continue;
            }
            else if (node is MethodCallExpression call
                && !(CanRewriteReceiver(call.Object) && CanTraverse(call.Object))
                && !call.Arguments.Any(CanTraverse))
            {
                return null;
            }

            return node;
        }

        return null;
    }

    private void FindSharedNodes(Expression node)
    {
        if (!CanTraverse(node))
        {
            return;
        }

        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (node is LambdaExpression)
        {
            _hasNestedLambda = true;
            return;
        }

        if (!_visited.Add(node))
        {
            if (!node.Type.IsByRefLike && !node.Type.IsByRef && !node.Type.IsPointer
                && !node.Type.IsFunctionPointer && node.Type != typeof(void))
            {
                _shared.Add(node);
            }

            return;
        }

        switch (node)
        {
            case BinaryExpression binary:
                FindSharedNodes(binary.Left);
                FindSharedNodes(binary.Right);
                break;
            case UnaryExpression unary:
                FindSharedNodes(unary.Operand);
                break;
            case ConditionalExpression conditional:
                FindSharedNodes(conditional.Test);
                FindSharedNodes(conditional.IfTrue);
                FindSharedNodes(conditional.IfFalse);
                break;
            case MemberExpression member when CanRewriteReceiver(member.Expression):
                FindSharedNodes(member.Expression);
                break;
            case NewExpression creation:
                FindSharedNodes(creation.Arguments);
                break;
            case NewArrayExpression array:
                FindSharedNodes(array.Expressions);
                break;
            case ListInitExpression initializer:
                FindSharedNodes(initializer.NewExpression.Arguments);
                FindSharedElements(initializer.Initializers);
                break;
            case MemberInitExpression initializer:
                FindSharedNodes(initializer.NewExpression.Arguments);
                foreach (var binding in initializer.Bindings)
                {
                    if (binding is MemberAssignment assignment)
                    {
                        FindSharedNodes(assignment.Expression);
                    }
                    else if (binding is MemberListBinding collection)
                    {
                        FindSharedElements(collection.Initializers);
                    }
                }

                break;
            case MethodCallExpression call:
                if (CanRewriteReceiver(call.Object))
                {
                    FindSharedNodes(call.Object);
                }

                FindSharedNodes(call.Arguments);
                break;
            case IndexExpression index:
                if (CanRewriteReceiver(index.Object))
                {
                    FindSharedNodes(index.Object);
                }

                FindSharedNodes(index.Arguments);
                break;
            case InvocationExpression invocation:
                FindSharedNodes(invocation.Expression);
                FindSharedNodes(invocation.Arguments);
                break;
        }
    }

    private void FindSharedNodes(IEnumerable<Expression> nodes)
    {
        foreach (var node in nodes)
        {
            FindSharedNodes(node);
        }
    }

    private void FindSharedElements(IEnumerable<ElementInit> elements)
    {
        foreach (var element in elements)
        {
            FindSharedNodes(element.Arguments);
        }
    }

    // Check the whole body. A sibling branch could capture the argument's
    // storage and let an outlined branch change it indirectly through a callback.
    private bool CanOutline(Expression? node)
    {
        if (node is null or ConstantExpression or DefaultExpression)
        {
            return true;
        }

        if (node is ParameterExpression variable)
        {
            return variable == parameter || scope?.Contains(variable) == true;
        }

        if (!_canOutline.TryGetValue(node, out var safe))
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            safe = node switch
            {
                BinaryExpression binary when IsOperator(binary) => CanOutline(binary.Left) && CanOutline(binary.Right),
                UnaryExpression unary when IsOperator(unary) => CanOutline(unary.Operand),
                ConditionalExpression conditional => CanOutline(conditional.Test)
                    && CanOutline(conditional.IfTrue) && CanOutline(conditional.IfFalse),
                MemberExpression member => CanReadReceiver(member.Expression) && CanOutline(member.Expression),
                NewExpression creation => !SpecificationExpressionBuilder.HasByRefParameters(creation.Constructor)
                    && creation.Arguments.All(CanOutline),
                NewArrayExpression array => array.Expressions.All(CanOutline),
                ListInitExpression initializer => CanOutline(initializer.NewExpression)
                    && initializer.Initializers.All(CanOutlineElement),
                MemberInitExpression initializer => CanOutline(initializer.NewExpression)
                    && initializer.Bindings.All(CanOutlineBinding),
                MethodCallExpression call => CanReadReceiver(call.Object) && CanOutline(call.Object)
                    && !SpecificationExpressionBuilder.HasByRefParameters(call.Method)
                    && call.Arguments.All(CanOutline),
                IndexExpression index => CanReadReceiver(index.Object) && CanOutline(index.Object)
                    && !SpecificationExpressionBuilder.HasByRefParameters(index.Indexer?.GetMethod)
                    && index.Arguments.All(CanOutline),
                InvocationExpression call => CanOutline(call.Expression)
                    && call.Expression.Type.GetMethod(nameof(Action.Invoke)) is { } invoke
                    && !SpecificationExpressionBuilder.HasByRefParameters(invoke)
                    && call.Arguments.All(CanOutline),
                LambdaExpression lambda => CanOutlineWithLambda(lambda),
                TypeBinaryExpression typeTest => CanOutline(typeTest.Expression),
                _ => false
            };
            _canOutline.Add(node, safe);
        }

        return safe;
    }

    private bool CanOutlineWithLambda(LambdaExpression lambda)
    {
        // A read-only capture is safe in a sibling. Keep the lambda and its delegate creation in the original scope.
        _lambdaFinder ??= new NestedLambdaFinder();
        var nestedScope = scope is null ? new HashSet<ParameterExpression>(ReferenceEqualityComparer.Instance)
            : new HashSet<ParameterExpression>(scope, ReferenceEqualityComparer.Instance);
        nestedScope.UnionWith(lambda.Parameters);
        return new SharedExpressionCompiler(parameter, nestedScope).CanOutline(lambda.Body);
    }

    private bool CanOutlineElement(ElementInit element) =>
        !SpecificationExpressionBuilder.HasByRefParameters(element.AddMethod) && element.Arguments.All(CanOutline);

    private bool CanOutlineBinding(MemberBinding binding) => binding switch
    {
        MemberAssignment assignment => !SpecificationExpressionBuilder.HasByRefParameters((assignment.Member as PropertyInfo)?.SetMethod)
            && CanOutline(assignment.Expression),
        MemberListBinding collection => !SpecificationExpressionBuilder.HasByRefParameters((collection.Member as PropertyInfo)?.GetMethod)
            && collection.Initializers.All(CanOutlineElement),
        _ => false
    };

    private bool CanReadReceiver(Expression? receiver) => !parameter.Type.IsValueType || receiver?.Type.IsValueType != true;

    // A method or property getter can mutate a value-type receiver in place. Keep its original storage.
    private static bool CanRewriteReceiver([NotNullWhen(true)] Expression? receiver) =>
        receiver?.Type is { IsValueType: false, IsByRef: false };

    private static bool CanTraverse(Expression? node) =>
        node is MethodCallExpression or InvocationExpression or NewExpression or NewArrayExpression
            or MemberInitExpression or ListInitExpression or IndexExpression or LambdaExpression
        || (node is MemberExpression member && CanRewriteReceiver(member.Expression))
        || IsOperator(node);

    private static bool IsOperator(Expression? node) => node switch
    {
        BinaryExpression { Conversion: null, CanReduce: false } binary =>
            binary.NodeType != ExpressionType.Assign && (binary.Method is null
                || (binary.NodeType is not (ExpressionType.AndAlso or ExpressionType.OrElse)
                    && !SpecificationExpressionBuilder.HasByRefParameters(binary.Method))),
        UnaryExpression { CanReduce: false } unary =>
            unary.NodeType is not (ExpressionType.Quote or ExpressionType.Throw)
            && !SpecificationExpressionBuilder.HasByRefParameters(unary.Method),
        ConditionalExpression => true,
        _ => false
    };

    [return: NotNullIfNotNull(nameof(node))]
    public override Expression? Visit(Expression? node)
    {
        if (node is null || !CanTraverse(node))
        {
            return node;
        }

        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (_rewritten.TryGetValue(node, out var rewritten))
        {
            return rewritten;
        }

        rewritten = base.Visit(node)!;
        if (_shared.Contains(node) && _lambdaFinder?.Contains(node) != true)
        {
            var compiled = Expression.Lambda(rewritten, parameter).Compile();
            rewritten = Expression.Invoke(Expression.Constant(compiled), parameter);
        }

        _rewritten.Add(node, rewritten);
        return rewritten;
    }

    protected override Expression VisitMethodCall(MethodCallExpression node) =>
        node.Update(CanRewriteReceiver(node.Object) ? Visit(node.Object) : node.Object, Visit(node.Arguments));

    protected override Expression VisitIndex(IndexExpression node) =>
        node.Update((CanRewriteReceiver(node.Object) ? Visit(node.Object) : node.Object)!, Visit(node.Arguments));

    protected override Expression VisitMemberInit(MemberInitExpression node) =>
        // The initializer needs a NewExpression. Its arguments can still call outlined delegates.
        node.Update(node.NewExpression.Update(Visit(node.NewExpression.Arguments)), Visit(node.Bindings, VisitMemberBinding));

    protected override Expression VisitListInit(ListInitExpression node) =>
        node.Update(node.NewExpression.Update(Visit(node.NewExpression.Arguments)), Visit(node.Initializers, VisitElementInit));

    protected override Expression VisitLambda<T>(Expression<T> node)
    {
        if (node.Parameters.Count != 1 || node.Parameters[0].IsByRef || node.ReturnType.IsByRef
            || !new ExpandedNodeCounter().ExceedsBudget(node.Body))
        {
            return node;
        }

        // A separate scope only permits outlining nodes that depend on the nested parameter.
        var body = RewriteBody(node.Body, node.Parameters[0]);
        return node.Update(body, node.Parameters);
    }

    private sealed class ExpandedNodeCounter : ExpressionVisitor
    {
        private int _remaining = NestedOutlineNodeBudget;

        public bool ExceedsBudget(Expression body)
        {
            Visit(body);
            return _remaining < 0;
        }

        public override Expression? Visit(Expression? node)
        {
            if (node is null || _remaining < 0)
            {
                return node;
            }

            // Count each occurrence because the underlying compiler expands shared nodes.
            if (--_remaining < 0 || node.NodeType is ExpressionType.Quote or ExpressionType.Extension)
            {
                return node;
            }

            RuntimeHelpers.EnsureSufficientExecutionStack();
            return base.Visit(node);
        }

        protected override Expression VisitBinary(BinaryExpression node)
        {
            if (node.Conversion is not null || !ReferenceEquals(node.Left, node.Right))
            {
                return base.VisitBinary(node);
            }

            var before = _remaining;
            Visit(node.Left);
            if (_remaining >= 0)
            {
                // Charge the second occurrence without walking the same subtree again.
                _remaining -= before - _remaining;
            }

            return node;
        }
    }

    private sealed class NestedLambdaFinder : ExpressionVisitor
    {
        private readonly Dictionary<Expression, bool> _containsLambda = new(ReferenceEqualityComparer.Instance);
        private bool _found;

        public bool Contains(Expression node)
        {
            _found = false;
            Visit(node);
            return _found;
        }

        public override Expression? Visit(Expression? node)
        {
            if (node is null || _found)
            {
                return node;
            }

            if (_containsLambda.TryGetValue(node, out var found))
            {
                _found = found;
                return node;
            }

            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (node is LambdaExpression)
            {
                _found = true;
            }
            else
            {
                base.Visit(node);
            }

            _containsLambda.Add(node, _found);
            return node;
        }
    }
}
