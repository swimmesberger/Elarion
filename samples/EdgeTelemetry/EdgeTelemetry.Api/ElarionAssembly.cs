using Elarion.Sql;

// Generation is on, and the host gets its bootstrapper, because it is an application that references Elarion
// (ADR-0152). No module is named switchable, so every module is always on.

// PostgreSQL provider trigger for the SQL mapper generator: [SqlJson] parameters bind as jsonb
// (a plain string parameter would fail PostgreSQL's type check for the meta column).
[assembly: UseElarionSql(Provider = SqlProvider.Npgsql)]
