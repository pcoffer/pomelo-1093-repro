# `ExecuteDelete` through an optional navigation generates invalid MySQL (1093) in the EF Core 10 ports

`ExecuteDelete` on entities filtered through an **optional** reference navigation generates a
`DELETE` whose subquery selects from the table being deleted from. MySQL rejects it.

```csharp
public class Child
{
    public int Id { get; set; }
    public int? ParentId { get; set; }   // optional FK ...
    public Parent? Parent { get; set; }  // ... so this navigation is optional
}

// Delete the children belonging to one parent:
await ctx.Children
    .Where(c => c.Parent!.Id == parentId)
    .ExecuteDeleteAsync();
```

generates:

```sql
DELETE `c`
FROM `Children` AS `c`          -- delete target ...
WHERE `c`.`Id` IN (
    SELECT `c0`.`Id`
    FROM `Children` AS `c0`     -- ... selected from again in the subquery
    LEFT JOIN `Parents` AS `p` ON `c0`.`ParentId` = `p`.`Id`
    WHERE `p`.`Id` = @parent_Id
)
```

which MySQL rejects:

```
MySqlConnector.MySqlException: You can't specify target table 'c' for update in FROM clause
```

Nothing exotic is required — no `Take`, no ordering, no owned types. Any filter that reaches
through an optional reference navigation is enough. Making the FK non-nullable makes it work.

The shipping EF Core 9 provider translates the same query correctly. The regression was
introduced by the EF Core 10 upgrade work, and it is **not confined to one branch** — three
separate in-flight EF 10 ports of Pomelo were checked and two carry the defect, including
[#2019](https://github.com/PomeloFoundation/Pomelo.EntityFrameworkCore.MySql/pull/2019),
which was built from source and confirmed to fail.

## Reported at

- [microting/Pomelo.EntityFrameworkCore.MySql#412](https://github.com/microting/Pomelo.EntityFrameworkCore.MySql/issues/412)
  — issue against the fork that ships the affected package.
- [PomeloFoundation/Pomelo.EntityFrameworkCore.MySql#2019](https://github.com/PomeloFoundation/Pomelo.EntityFrameworkCore.MySql/pull/2019#issuecomment-5015407242)
  — comment on the EF Core 10 upgrade PR, which carries the same defect.

## Which branches are affected

The provider decides whether it can emit a multi-table `DELETE` in
`MySqlQueryableMethodTranslatingExpressionVisitor.IsValidSelectExpressionForExecuteDelete`.
The two affected branches restrict the joins they will accept to inner joins only:

```csharp
selectExpression.Tables.Skip(1).All(t => t is InnerJoinExpression);
//                                       ^^^ a LeftJoinExpression fails here
```

An optional reference navigation produces a `LeftJoinExpression`, fails that check, and EF Core
falls back to subquery pushdown — which is invalid on MySQL.

| Branch / PR | Override | Restricts to `InnerJoinExpression` | Affected |
|---|---|---|---|
| `pomelo main` — ships EF Core 9 | 3-arg | no | no — **verified by running it** |
| `microting/master` — [#2026](https://github.com/PomeloFoundation/Pomelo.EntityFrameworkCore.MySql/pull/2026), builds the `Microting.EntityFrameworkCore.MySql` package | 1-arg | **yes** | **yes — verified by running it** |
| `lauxjpn:upgrade/10.0.0` — [#2019](https://github.com/PomeloFoundation/Pomelo.EntityFrameworkCore.MySql/pull/2019) | 1-arg | **yes**, same restriction | **yes — verified by running it** |
| `ffquintella:Upgrade-to-Ef10` — [#2043](https://github.com/PomeloFoundation/Pomelo.EntityFrameworkCore.MySql/pull/2043) | 1-arg | no | probably not — source read only |

#2019 was verified by building the branch from source at commit
[`86bbaa2`](https://github.com/lauxjpn/Pomelo.EntityFrameworkCore.MySql/commit/86bbaa2e992a8825f997c59e819d874e88cffecb)
(`Pomelo.EntityFrameworkCore.MySql 10.0.0-preview.1.efcore.10.0.0`, EF Core 10.0.0) and running
the same `Repro.cs` against it via a `ProjectReference`. It emits SQL byte-identical to the
Microting package and fails on scenarios A and B in exactly the same way.

Only #2043 remains unverified by execution; it was determined by reading its source.

### How the three EF 10 ports differ

The affected branches share the `InnerJoinExpression` restriction verbatim, but their predicates
are otherwise not identical, and #2043 differs from both:

| Condition | `pomelo main` (EF 9) | #2043 | #2019 | `microting/master` |
|---|---|---|---|---|
| `Offset` / `GroupBy` / `Having` | yes | yes | yes | yes |
| `Tables.Count == 1 \|\| Orderings.Count == 0` | yes | yes | rejects all orderings | yes |
| `Limit is null` | — | — | yes | yes |
| `Tables[0] is TableExpression` | — | — | yes | yes |
| `Tables.Skip(1).All(t => t is InnerJoinExpression)` | — | — | **yes** | **yes** |

#2043's predicate is a straight port of the EF 9 condition to the new overload, which is why it
appears unaffected. #2019 and `microting/master` rewrote it and added three restrictions; only
the last one causes this bug. The `Limit` and `Tables[0]` checks look like deliberate hardening,
so **a fix should relax the join restriction specifically rather than revert to #2043's version.**

Returning `false` here is always safe — it just forgoes the optimization. Returning `true` for a
shape the provider cannot emit is the dangerous direction. Which predicate is correct depends on
what `MySqlQuerySqlGenerator.VisitDelete` can actually emit, so it is a maintainer call.

### Suggested fix

MySQL's multi-table `DELETE` supports `LEFT JOIN` — scenario A below is exactly that shape and
runs fine under EF Core 9. Accepting `LeftJoinExpression` alongside `InnerJoinExpression` looks
like the fix. (Alternatively, wrapping the subquery in a derived table would also be valid MySQL.)

## Repro results

| Scenario | Join in subquery | EF 9 / Pomelo 9.0.0 | EF 10 / Microting 10.0.10 |
|---|---|---|---|
| A — optional nav, filter on key (`c.Parent.Id == id`) | `LEFT JOIN` | OK, 2 rows | **1093** |
| B — optional nav, filter on property (`c.Parent.Name == "p1"`) | `LEFT JOIN` | OK, 2 rows | **1093** |
| C — required nav, filter on property (`c.Parent.Name == "p1"`) | `INNER JOIN` | OK, 2 rows | OK, 2 rows |

The dividing line is `LEFT JOIN` vs `INNER JOIN` — i.e. whether the navigation is optional.
Scenario C passing confirms the hook is wired up and working; the predicate is simply too narrow.

For scenario A the EF 10 ports generate the invalid subquery shown at the top of this file.
EF Core 9 translates the same query to a valid multi-table `DELETE` instead — note that it keeps
the `LEFT JOIN` and simply deletes through it, with no subquery and no repeat of `Children`:

```sql
DELETE `c`
FROM `Children` AS `c`
LEFT JOIN `Parents` AS `p` ON `c`.`ParentId` = `p`.`Id`
WHERE `p`.`Id` = @__parent_Id_0
```

This is the shape the affected branches decline to emit, and it is what makes the join-kind
restriction look like the wrong call: MySQL accepts `LEFT JOIN` here perfectly well.

## How the regression got in

EF Core 10 declares **two** overloads of `IsValidSelectExpressionForExecuteDelete`:

| | `(SelectExpression)` | `(SelectExpression, StructuralTypeShaperExpression, out TableExpression)` |
|---|---|---|
| EF Core 9 | — | declares |
| Pomelo 9.0.0 | — | overrides |
| EF Core 10 | declares | declares |
| Microting 10.0.10 / #2019 | overrides | — |

The EF 10 ports moved to the new single-argument overload and rewrote the predicate from scratch.
The shipping EF 9 code on `pomelo main` imposes no join-kind restriction at all:

```csharp
protected override bool IsValidSelectExpressionForExecuteDelete(
    SelectExpression selectExpression,
    StructuralTypeShaperExpression shaper,
    [NotNullWhen(true)] out TableExpression tableExpression)
{
    if (selectExpression.Offset == null
        && selectExpression.GroupBy.Count == 0
        && selectExpression.Having == null
        && (selectExpression.Tables.Count == 1 || selectExpression.Orderings.Count == 0))
    { ... }
```

whereas the rewrite on
[`microting/master`](https://github.com/microting/Pomelo.EntityFrameworkCore.MySql/blob/master/src/EFCore.MySql/Query/Internal/MySqlQueryableMethodTranslatingExpressionVisitor.cs)
added one:

```csharp
protected override bool IsValidSelectExpressionForExecuteDelete(SelectExpression selectExpression)
    => selectExpression is { Offset: null, GroupBy: [], Having: null } &&
       (selectExpression.Tables.Count == 1 || (selectExpression.Orderings.Count == 0 && selectExpression.Limit is null)) &&
       selectExpression.Tables[0] is TableExpression &&
       selectExpression.Tables.Skip(1).All(t => t is InnerJoinExpression);
```

## Environment

- Fails on **Microting.EntityFrameworkCore.MySql 10.0.10** (EF Core 10.0.10, .NET 10). Also
  reported on 10.0.9 — a version bump is not a fix.
- Passes on **Pomelo.EntityFrameworkCore.MySql 9.0.0** (EF Core 9.0.0, .NET 9).
- MySQL 8.0.
- Originally hit via OpenIddict's EF Core store deleting an application, which cascades to its
  tokens — `OpenIddictToken.Application` is an optional navigation, hence the `LEFT JOIN`.
  Workaround for OpenIddict users: `DisableBulkOperations()` on the EF Core builder, which
  routes the store through per-entity deletes.

## Running it

```bash
docker compose up -d          # MySQL 8.0 on port 3307
dotnet run --project Pomelo1093.Ef9    # expect: 3 scenarios OK
dotnet run --project Pomelo1093.Ef10   # expect: A and B throw 1093, C OK
docker compose down -v
```

Requires the .NET 9 and .NET 10 SDKs. Each project prints the EF Core and provider assembly it
actually loaded, so the results are self-evidencing.

## Layout

| File | |
|---|---|
| [`Repro.cs`](Repro.cs) | Entire repro — model, three scenarios, SQL logging. Shared by both projects. |
| [`Pomelo1093.Ef9`](Pomelo1093.Ef9) | net9.0, `Pomelo.EntityFrameworkCore.MySql` 9.0.0 |
| [`Pomelo1093.Ef10`](Pomelo1093.Ef10) | net10.0, `Microting.EntityFrameworkCore.MySql` 10.0.10 |
| [`docker-compose.yml`](docker-compose.yml) | MySQL 8.0 |

Both projects compile the same `Repro.cs`; they differ only in target framework and provider
package version.
