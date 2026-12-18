# Linked-server cohort SQL

Command: `ViewCohortLinkedServerSql` (project `RdmpLinkedServerCohortSql`).

This command writes T-SQL that runs on one server even when the cohort's sets live on several SQL Servers.
RDMP's own "Query Builder SQL/Results (No Cache)" view writes one statement that names tables on every server,
and that statement fails when the sets are on different servers. This command reads each remote set through
`OPENQUERY` over a linked server, so the whole script runs on the home server.

The command only writes text. It reads the RDMP catalogue, opens no data connection, reads no stored
credential and runs nothing. Whoever runs the script does so in their own SQL tool, under their own login.

## Words used here

- **Home server**: the server the script runs on. The script's first lines name it.
- **Linked server**: another SQL Server that the home server reads from with `OPENQUERY`.
- **Patient index table**: a set that other sets join to.
- **Temporary table (temp table)**: a table whose name starts with `#`. SQL Server keeps it only for the query
  window that made it.
- **Collation**: the rules SQL Server uses to compare and sort text, for example whether `'a'` equals `'A'`.
- **Alias**: a name given to a column, written after `AS`, for example `COUNT(*) AS n`.
- **Metadata**: what RDMP's catalogue records about a table or column: its server, database, type and collation.

## Two scripts

- **Staged, to run.** The script first copies each set and patient index table that lives on a linked server
  into a temp table, so the linked servers are only used for those copies. Next it runs each set on the home server
  as its own statement into a temp table, as RDMP's cached build does. Last it combines the temp tables with
  UNION, INTERSECT and EXCEPT, as the cohort tree says. It returns a count table (one row per set, in the
  order the cohort tree combines them, with the set's ID and temp table, then a "Final cohort" row), and then
  the cohort, which it also keeps in `#rdmp_cohort`.

  After the script fills a set's temp table, it removes the rows that have no patient identifier (NULL), with
  a DELETE on that temp table. RDMP's cache throws those rows away when it stores a set, so the count table
  and the cohort agree with RDMP's cached build. Without this step a NULL could reach the cohort, because SQL
  Server treats two NULLs as equal in UNION, INTERSECT and EXCEPT. A blank identifier is not NULL and stays.
  RDMP's cache cannot store a set that has one. A patient index table keeps all its rows. The script for
  inspection shows RDMP's SQL, so it still returns the NULL.
- **For inspection only.** One statement: RDMP's own no-cache SQL with the remote parts in `OPENQUERY`. SQL
  Server plans it as one query, which can be very slow for a cohort with heavy sets. The header says not to
  run it on production. (In the code it is called the composite.)

The staged script names its temp tables as follows: `#rdmp_s<set ID>` holds a set from the home server,
`#rdmp_r<set ID>` a set copied from a linked server, `#rdmp_pit<patient index ID>` a patient index table copied
from a linked server, and `#rdmp_cohort` the final cohort. It keeps them after the run, so you can inspect
each set. To run the script again after you change the cohort, close the query window first, or run the
DROP TABLE lines at the end of the script (remove the `--` before each).

## Queries on linked servers

Each query on a linked server uses the **USE form**: `EXEC('USE [database] ...') WITH RESULT SETS (...)`. It
switches to the right database itself, so it works whatever the link login's default database is. It declares
the columns RDMP selects for that set, in RDMP's order, with types from the catalogue. Synchronise each remote
table in RDMP first, so the catalogue has its current column types.

When the plugin cannot describe a set's columns, it uses the **checked form** instead, and the header and a
warning give the reason: a column type it cannot work out, a column collation the catalogue does not record, a
count without an alias, or a column order that is not certain. The checked form runs in the link login's
default database, after checking that it is the right one, and stops with an error if it is not. Fixing the
reason brings back the USE form.

Each `OPENQUERY` block runs on the linked server under the login that the linked server maps the caller's
login to (`sys.linked_logins`). The linked server may use a shared login. The header names each linked server.

## Menu and command line

Right-clicking a cohort identification configuration, or a project's association to one, shows a
**Linked Servers SQL** submenu with four entries: "Query Builder SQL (Linked Servers, staged, to run)" and
"Query Builder SQL (Linked Servers, for inspection only)", each also with "save to file...". A script longer
than 20,000 characters goes to the save dialog.

The command takes three arguments in this order: the cohort, the output file (or `null`), and `true` for the
staged script. These forms were checked on RDMP 9.3.0 (`rdmp ViewCohortLinkedServerSql ...` without `cmd` also
works):

```
rdmp cmd ViewCohortLinkedServerSql CohortIdentificationConfiguration:<id> out.sql true   # staged script, to a file
rdmp cmd ViewCohortLinkedServerSql CohortIdentificationConfiguration:<id> null true      # staged script, printed
rdmp cmd ViewCohortLinkedServerSql CohortIdentificationConfiguration:<id> out.sql        # script for inspection, to a file
```

The command refuses a file named `true` or `false` and shows the correct arguments. Without this check,
`<id> true` would save the script for inspection to a file named `true`.

## Limits and refusals

Every refusal names the set or table, says why, and says what to do. The command refuses a cohort when:

- the home server or a linked server is not Microsoft SQL Server (it checks each table's `DatabaseType`);
- RDMP records no server or no database for a table;
- the tables of one set are on different servers, or a set on a linked server and its patient index table are
  on different servers;
- a set on a linked server, with its patient index table, reads from more than one database. The plugin sends
  one query per set to a linked server, and that query uses one database. This is a limit of the plugin, not
  of SQL Server;
- a set joins more than one patient index table, or a patient index table uses another one;
- a set reads from an API instead of a table;
- the query for a linked server is longer than `OPENQUERY` accepts (8,000 characters, or 4,000 with non-ASCII
  text).

The staged script also refuses three cases, which the script for inspection still writes:

- A text column could compare differently in a temp table (`StagedCollationUnknown`), for example a number cast
  to text or a CASE. Add `COLLATE <collation name>` at the end of the column's SQL. A plain column, or MIN or
  MAX of one, is never refused. If the expression already has a COLLATE inside it, a COLLATE at the end does
  not help, and moving it can change the result.
- RDMP's column order is not certain (`StagedColumnOrderAmbiguous`): two columns have the same Order, or two
  Orders are so far apart that RDMP's comparison overflows. Give each column a different, small Order.
- A column has no name, or two names differ only by case (`ExpressionIdentifierNeedsAlias`). Give the column
  an alias.

A set with TOP X gets a warning: RDMP writes TOP X without ORDER BY, so SQL Server may keep different rows on
each run.

One known defect remains for date and time columns. When RDMP's catalogue records a `datetime2` column without
its precision, the plugin reads that column from a linked server as `datetime2(7)`. The value stays the same,
but its text gains zeros: `.789` becomes `.7890000`. A filter on the home server that turns the column into
text with fractions of a second, for example `CONVERT(varchar, col, 121)`, can then miss patients, without an
error. This can only happen for a column that a patient index table on a linked server returns. Comparisons
with a date, `YEAR()`, `DATEDIFF`, and columns of type `date` or `datetime` are not affected. `time` and
`datetimeoffset` take the same path in the plugin and were not tested. To avoid the defect, give the column
its real precision in RDMP, for example `CAST(stamp AS datetime2(3)) AS stamp`. The staged script's header
lists the columns that each linked server returns, with their types.

## Patient identifiers with different collations

A temp table keeps the collation of each set's patient identifier. SQL Server cannot combine two text columns
that have different collations: the statement stops with error 468 (collation conflict). RDMP's own query for
such a cohort stops with the same error. RDMP's cached build works, because the cache stores every set's
identifier under the cache database's collation.

The staged script avoids the error when all of these hold:

- The catalogue records different collations for the identifiers of two sets.
- No identifier has a COLLATE in the script's last statement, the one that combines the temp tables.
- No identifier is recorded with a type that is not a character type, such as a number or a `uniqueidentifier`.
- The identifier is at the same column position in every set.

The last statement then reads identifiers under one collation, and warnings in the script's header say what
the script did.

- When the catalogue records the collation of the first set's identifier, the script uses that collation. It
  adds `COLLATE <that collation>` to each set whose recorded collation differs.
- Otherwise the script uses the home database's default collation. It adds `COLLATE DATABASE_DEFAULT` to every
  identifier that the catalogue records as a character column: `char`, `varchar`, `nchar`, `nvarchar` or
  `sysname`.

The first warning names the sets that got a COLLATE (their number, when there are more than five), the
collation the script uses, and two sets whose recorded collations differ. The COLLATE can change which
identifiers match, for example whether `a1` and `A1` are the same. Sets without COLLATE keep their own
collation when they are compared only with each other.

If the plugin could not check some sets, a second warning names them, each with the reason: the identifier's
SQL is not just the name of its catalogue column, the catalogue records no type or no collation for it, or
the catalogue records a type that the plugin does not know as a character type. The last one happens for a
user-defined type. The script reads those identifiers as they are.

In every other case the staged script is written without any added COLLATE, so that a cohort whose staged
script already runs keeps its result. SQL Server may be able to combine the sets without help in these cases:

- An identifier already has a COLLATE in the last statement. A set on the home server has one when its
  identifier's SQL ends with COLLATE. A set on a linked server has one when the catalogue records its
  collation and the first set's, and they differ: the script then reads it under the first set's collation.
  A COLLATE in the SQL of a set on a linked server does not count, because it stays in the query that runs on
  that server. One COLLATE can let SQL Server combine all the sets, and how far it reaches depends on the set
  operations and their brackets. The plugin does not work that out.
- An identifier is a number, a `uniqueidentifier` or another type that is not a character type. SQL Server
  then converts the text it is compared with, and collations play no part in that comparison.
- The identifiers are at different column positions. SQL Server compares columns by position, so two
  identifiers with different collations may never be compared with each other.

The script for inspection never changes: it shows RDMP's SQL.

One limit remains. The plugin takes an identifier that it cannot verify for text. If such an identifier is in
fact a number or a `uniqueidentifier`, the cohort may have run without help, and the script then gets a
COLLATE that it did not need. For identifiers made of digits only, such as CHI, a COLLATE cannot change which
identifiers match.

The staged script can therefore still stop with error 468:

- The catalogue does not record the collation of a set that differs.
- A set that the plugin could not check differs from the sets it is compared with.
- An identifier already has a COLLATE, but that COLLATE does not reach the sets that differ.
- An identifier of another type takes part, but not in the comparison of the sets that differ.

To see each temp table's collation, run this in the same query window after the error:

```sql
SELECT LEFT(t.name, CHARINDEX('___', t.name) - 1) AS [table], c.name AS [column], c.collation_name
FROM tempdb.sys.tables AS t JOIN tempdb.sys.columns AS c ON c.object_id = t.object_id
WHERE t.name LIKE '#rdmp[_]%'
  AND t.object_id = OBJECT_ID('tempdb..' + LEFT(t.name, CHARINDEX('___', t.name) - 1))
ORDER BY c.collation_name, [table];
```

Then do one of these, and compare the result with RDMP's cached build:

- If the catalogue did not record the collation, synchronise the set's table in RDMP and write the script
  again.
- In the script's last statement, add a COLLATE after the identifier of each set that differs, for example
  `SELECT [chi] COLLATE Latin1_General_BIN AS [chi] FROM #rdmp_s123`. If other lines of the last statement
  already have a COLLATE, copy that one: two different COLLATE clauses also stop with error 468. Otherwise use
  the collation of the other sets.

To compare the result with RDMP's cached build, compare the two patient lists under a binary collation, with
the length of each identifier and the number of rows per identifier. A collation that ignores case can hide a
difference: it treats `a1` and `A1` as the same patient, while the two lists may hold different ones. A
binary collation still treats a value and the same value followed by spaces as equal, so the length is needed
too. EXCEPT ignores how often an identifier occurs, so the number of rows is needed as well. For example,
with the cached patient list in a temp table `#rdmp_cache`:

```sql
;WITH lists AS (
    SELECT 1 AS src, CONVERT(nvarchar(max), [chi]) COLLATE Latin1_General_BIN2 AS id FROM #rdmp_cohort
    UNION ALL
    SELECT 2, CONVERT(nvarchar(max), [chi]) COLLATE Latin1_General_BIN2 FROM #rdmp_cache
), frequencies AS (
    SELECT id, DATALENGTH(id) AS bytes,
           COUNT_BIG(CASE WHEN src = 1 THEN 1 END) AS staged,
           COUNT_BIG(CASE WHEN src = 2 THEN 1 END) AS cached
    FROM lists
    GROUP BY id, DATALENGTH(id)
)
SELECT COALESCE(SUM(staged), 0) AS staged_rows, COALESCE(SUM(cached), 0) AS cached_rows,
       COUNT_BIG(CASE WHEN staged <> cached THEN 1 END) AS identifiers_with_different_counts
FROM frequencies;
```

The two lists hold the same patients when `staged_rows` equals `cached_rows` and
`identifiers_with_different_counts` is 0. The query returns only counts, no patient identifier.

## Tests

The tests are in `HICPluginTests/LinkedServerCohortSql/`. Tests without a database check where each set runs,
the header, both scripts, the staged refusals, the collation warnings, and the menu and command-line
arguments. Each message that tells the user to do something has a test that does it and checks that the cohort
then builds.
`LoopbackDatabaseTests` create test databases and a loopback linked server (one that points back to the same
server), run both scripts, and compare them with RDMP's query builder and with hand-calculated results. They
are Inconclusive when the test login cannot create a linked server, for example on LocalDB; set
`RDMP_LINKED_REQUIRE_LINK=1` to make that a failure.
