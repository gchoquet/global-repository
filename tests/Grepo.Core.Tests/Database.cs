namespace Grepo.Core.Tests;

/// <summary>
/// The integration tests run in parallel, each in its own schema of one database. Creating and dropping those schemas
/// takes turns: PostgreSQL can fail a schema creation ("could not open relation with OID") while another is dropped.
/// </summary>
public static class Database
{
    public static readonly SemaphoreSlim Schemas = new(1, 1);
}
