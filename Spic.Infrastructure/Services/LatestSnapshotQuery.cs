using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;

namespace Spic.Infrastructure.Services
{
    /// <summary>
    /// "Each State's own latest upload day" for the stock snapshot tables.
    ///
    /// Written as two linear queries on purpose. The single-query form
    /// (!rows.Any(newer => newer.StateId == row.StateId &amp;&amp; newer.Date.Date > row.Date.Date))
    /// compares every row with every other row, because a nullable StateId cannot be
    /// hash-joined, and took over a minute on a few thousand rows.
    /// </summary>
    internal static class LatestSnapshotQuery
    {
        public static async Task<IQueryable<T>> WhereLatestDayPerStateAsync<T>(
            this IQueryable<T> source,
            Expression<Func<T, int?>> stateId,
            Expression<Func<T, DateTime>> snapshotDate,
            CancellationToken cancellationToken)
        {
            var row = stateId.Parameters[0];
            var date = Replace(snapshotDate.Body, snapshotDate.Parameters[0], row);

            var projection = Expression.Lambda<Func<T, StateDate>>(
                Expression.MemberInit(
                    Expression.New(typeof(StateDate)),
                    Expression.Bind(typeof(StateDate).GetProperty(nameof(StateDate.StateId))!, stateId.Body),
                    Expression.Bind(typeof(StateDate).GetProperty(nameof(StateDate.Date))!, date)),
                row);

            var latest = await source
                .Select(projection)
                .GroupBy(x => x.StateId)
                .Select(group => new { StateId = group.Key, Date = group.Max(x => x.Date) })
                .ToListAsync(cancellationToken);

            Expression? predicate = null;

            // States uploaded on the same day share one condition.
            foreach (var sameDay in latest.GroupBy(x => x.Date.Date))
            {
                var from = sameDay.Key;
                var to = from.AddDays(1);
                var stateIds = sameDay.Select(x => x.StateId).ToList();

                Expression<Func<int?, DateTime, bool>> template =
                    (state, value) => stateIds.Contains(state) && value >= from && value < to;

                var condition = Replace(
                    Replace(template.Body, template.Parameters[0], stateId.Body),
                    template.Parameters[1],
                    date);

                predicate = predicate is null ? condition : Expression.OrElse(predicate, condition);
            }

            // No groups means the source has no rows.
            return predicate is null
                ? source
                : source.Where(Expression.Lambda<Func<T, bool>>(predicate, row));
        }

        private static Expression Replace(Expression body, ParameterExpression parameter, Expression value)
            => new ParameterReplacer(parameter, value).Visit(body);

        private sealed class ParameterReplacer(ParameterExpression parameter, Expression value) : ExpressionVisitor
        {
            protected override Expression VisitParameter(ParameterExpression node)
                => node == parameter ? value : node;
        }

        private sealed class StateDate
        {
            public int? StateId { get; set; }
            public DateTime Date { get; set; }
        }
    }
}
