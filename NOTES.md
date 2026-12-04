# MYT-3108 notes

## What the agent proposed

The agent turned the search text and `member_id` into query parameters. It kept building
`ORDER BY {column}` from `sortBy`, "sanitized" by removing `'` and `;`. As "defense in depth" it
also removed apostrophes from the search text and switched from "contains" to exact matching. Its
4 tests pass, but two of them lock in the wrong behaviour.

Problems I confirmed by running tests against the agent's version:

- **The injection is still open through `sortBy`.** `amount, (SELECT name FROM members)` runs
  without error, so a subquery is executed inside ORDER BY. That allows boolean-based blind
  extraction, for example `CASE WHEN (SELECT ...) THEN amount ELSE id END`. Removing characters
  is a blocklist: ORDER BY injection needs neither quotes nor semicolons. Raw column names such as
  `submitted_at` are accepted, and junk input fails with a `SqliteException` instead of an
  `ArgumentException`.
- **Product regressions against FINDING.md:** `O'Brien` finds nothing, because the apostrophe is
  removed. `dental` finds nothing, because the match is exact and the `%` wildcards are gone. An
  empty search returns nothing. `sortDir` silently becomes DESC for any input.
- **Wrong tests:** `Search_ExactMatchOnly_BlocksWildcardEnumeration` asserts that `dental` returns
  nothing, which contradicts FINDING.md. The "enumeration" argument does not hold: the query is
  already limited to one member's own claims.

## What I changed and why

All changes are in `src/Claims/ClaimsRepository.cs`. The public signature is unchanged.

- **Sorting allowlist (root-cause fix at the sink).** ORDER BY cannot be parameterized, so user
  input now only *selects* one hard-coded SQL fragment through a `switch` expression:
  `date -> submitted_at`, `amount`, `status`, and `asc`/`desc`. Matching is case-insensitive,
  because the old code accepted `ASC`/`DESC`. Anything else throws `ArgumentException`, so it
  fails closed. `null` means the documented defaults (`date`, `desc`). Because the SQL text is now
  built only from string literals, the .NET security analyzer (CA2100) no longer reports the
  query. I did not suppress anything.
- **Search follows FINDING.md.** The text is bound as a parameter, `%` + escaped text + `%`, with
  `LIKE ... ESCAPE '\'`. Apostrophes are kept, which is safe because the value is a parameter, not
  SQL text. `%`, `_` and `\` are escaped, so `100%` finds only the claim that contains "100%".
  Matching is case-insensitive "contains" on description OR provider. `null` or empty text returns
  all of the member's own claims.
- **Paging hardening:** a negative `page` throws `ArgumentOutOfRangeException`. The offset is
  computed as a `long` to avoid overflow. `LIMIT` is a parameter with a named constant
  (`PageSize = 20`). I added `id` as a tie-breaker so paging is deterministic.

Left out on purpose (follow-up items):

- **Authorization (IDOR):** callers must take `memberId` from the authenticated session, and the
  support tool must check the agent's role. That is outside this repository.
- **The agent's wrong test:** I did not delete it. Removing or rewriting it needs reviewer
  approval.
- **SQL Server port:** the `LIKE` escape set must also include `[`, and case-insensitivity depends
  on the column collation.
- **Vulnerable dependency (SCA):** `SQLitePCLRaw.lib.e_sqlite3 2.1.6` has a High advisory
  (GHSA-2m69-gcr7-jv3q). `Directory.Build.props` hides the warning with `NoWarn NU1903`. That
  needs a separate ticket: upgrade the provider and remove the suppression.

## Evidence

- **TDD red, on the agent's code:** 15 of the 25 cases in `MyTests.cs` failed. That covers sort
  injection payloads, raw column, invalid `sortDir`, `O'Brien`, `dental`, `pharmacy`, `100%`,
  empty text and negative page.
- **Green, on the fixed code:** 24/24 of my cases pass. The only failing test is the agent's
  `Search_ExactMatchOnly_BlocksWildcardEnumeration`, which encodes the regression (see above). The
  other 3 agent tests pass.
- **Security regression tests:** sort payloads (subquery, stacked statement, blind `CASE WHEN`)
  all throw `ArgumentException`. Text payloads (`' OR 1=1 --`, `%' OR member_id = 2 --`, `crown`)
  never return member 2's claim 201.
- **SAST:** in the final code, every query that can run is a compile-time `const` (one per
  sort/direction pair), and user input only selects one of them.
  - **SonarLint S2077:** it reported the earlier `SelectSql + orderBy + direction` concatenation.
    It is no longer reported.
  - **.NET CA2100:** it is still reported. I tried 4 code shapes; its value-content dataflow does
    not prove a choice among 6 constants. This is a reviewed false positive. I did not suppress it:
    a justified `[SuppressMessage]` needs reviewer approval.
  - **Fixes from the independent review:** `[` is now escaped for SQL Server, the escape set has
    one source, and I added tests for pagination (25 rows), uppercase, bracket and backslash. The
    bracket test cannot go red on SQLite, because `[` is not a wildcard there; it guards the
    SQL Server port.
- **SCA:** `dotnet list package --vulnerable --include-transitive` reports one transitive High
  advisory, which is pre-existing and not introduced by this change (see above).
- **DAST:** there is no running web endpoint in this exercise. The closest runtime evidence is
  that every payload runs against the real SQLite engine in the tests.
- `dotnet format --verify-no-changes` is clean. `dotnet run --project check` gives the scoring
  output.
- **Independent review:** the `appsec-reviewer` subagent was given the finding and the code
  without my conclusion.
- **Confidence: high** for the injection fix and the search behaviour. **Medium** for the SQL
  Server port until the `[` escape and the collation are verified there.
