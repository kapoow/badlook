namespace Badlook.Storage.Database.Migrations;

/// <summary>
/// One schema step. After it runs, the database's PRAGMA user_version is set to <see cref="Version"/>.
/// </summary>
public sealed record SqliteMigration(
    int Version,
    string Name,
    string Sql
);
