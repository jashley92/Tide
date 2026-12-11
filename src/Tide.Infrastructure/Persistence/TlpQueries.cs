using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Tide.Domain.Enums;

namespace Tide.Infrastructure.Persistence;

/// <summary>
/// Lets queries use <see cref="Tlp.Within(TlpLevel, TlpLevel)"/> and its siblings. EF can't translate a method call, so
/// before a query is compiled each predicate (Within, Above, Below, AtLeast) is replaced by the comparison it stands for:
/// <c>Tlp.Within(a.Tlp, c)</c> becomes <c>a.Tlp &lt;= c</c>, and the nullable form becomes
/// <c>a.Tlp == null || a.Tlp &lt;= c</c>, exactly what call sites wrote by hand before, so the SQL and the query budget
/// are unchanged.
/// </summary>
internal sealed class TlpQueries : IQueryExpressionInterceptor
{
    public static readonly TlpQueries Instance = new();

    public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData) =>
        Rewriter.Instance.Visit(queryExpression);

    private sealed class Rewriter : ExpressionVisitor
    {
        public static readonly Rewriter Instance = new();

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            if (node.Method.DeclaringType != typeof(Tlp)) return base.VisitMethodCall(node);
            var compare = node.Method.Name switch
            {
                nameof(Tlp.Within) => ExpressionType.LessThanOrEqual,
                nameof(Tlp.Above) => ExpressionType.GreaterThan,
                nameof(Tlp.Below) => ExpressionType.LessThan,
                nameof(Tlp.AtLeast) => ExpressionType.GreaterThanOrEqual,
                _ => (ExpressionType?)null
            };
            if (compare is not { } op) return base.VisitMethodCall(node);
            if (node.Arguments.Count != 2 || node.Arguments[1].Type != typeof(TlpLevel)
                || (node.Arguments[0].Type != typeof(TlpLevel) && node.Arguments[0].Type != typeof(TlpLevel?)))
                throw new InvalidOperationException($"Tlp.{node.Method.Name}({string.Join(", ", node.Arguments.Select(a => a.Type.Name))}) has no rewrite for a query.");

            var marking = Visit(node.Arguments[0]);
            var ceiling = Visit(node.Arguments[1]);
            var nullable = Nullable.GetUnderlyingType(marking.Type) is not null;
            var comparison = Expression.MakeBinary(op, Number(marking, nullable), Number(ceiling, nullable));
            // Unmarked is within a ceiling (and never above one): the rule the nullable overloads state.
            return nullable && op == ExpressionType.LessThanOrEqual
                ? Expression.OrElse(Expression.Equal(marking, Expression.Constant(null, marking.Type)), comparison)
                : comparison;
        }

        // The marking as its number, as the compiler lowers an enum comparison; lifted to int? when either side may be null.
        private static Expression Number(Expression e, bool lifted)
        {
            if (Nullable.GetUnderlyingType(e.Type) is not null) return Expression.Convert(e, typeof(int?));
            var n = Expression.Convert(e, typeof(int));
            return lifted ? Expression.Convert(n, typeof(int?)) : n;
        }
    }
}
