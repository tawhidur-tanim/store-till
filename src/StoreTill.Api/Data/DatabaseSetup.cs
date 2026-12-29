using Dapper;
using Microsoft.Data.SqlClient;

namespace StoreTill.Api.Data;

public class DatabaseSetup(DatabaseSettings settings)
{
    private const int TimedOut = -2;

    static DatabaseSetup() => Sql.UsePreciseTimes();

    /// <summary>For local use: creates the database if it is missing, then runs the scripts in db/changes it hasn't had yet.</summary>
    public async Task CreateAsync()
    {
        var database = new SqlConnectionStringBuilder(settings.ConnectionString);
        var name = database.InitialCatalog;
        database.InitialCatalog = "master";
        await using (var master = new SqlConnection(database.ConnectionString))
        {
            await master.ExecuteAsync("""
                if db_id(@name) is null
                begin
                    declare @sql nvarchar(300) = N'create database ' + quotename(@name);
                    exec (@sql);
                end
                """, new { name });
            try
            {
                // Readers don't wait for writers. Without this, reading refunds could deadlock. It is the default in Azure SQL.
                // It can't be changed while the database is in use, so it gives up soon instead of cutting anyone off.
                await master.ExecuteAsync("""
                    if exists (select 1 from sys.databases where name = @name and is_read_committed_snapshot_on = 0)
                    begin
                        declare @sql nvarchar(300) = N'alter database ' + quotename(@name) + N' set read_committed_snapshot on';
                        exec (@sql);
                    end
                    """, new { name }, commandTimeout: 5);
            }
            catch (SqlException e) when (e.Number == TimedOut)
            {
                throw new InvalidOperationException($"Could not turn on read_committed_snapshot for {name}. Stop everything using it and try again.", e);
            }
        }

        await using var db = new SqlConnection(settings.ConnectionString);
        await db.ExecuteAsync("""
            if object_id('dbo.changes') is null
            create table dbo.changes
            (
                name   varchar(100) not null constraint pk_changes primary key,
                ran_at datetime2(3) not null constraint df_changes_ran_at default sysutcdatetime()
            );
            """);
        var assembly = typeof(DatabaseSetup).Assembly;
        var done = await db.QueryAsync<string>("select name from dbo.changes");
        foreach (var change in assembly.GetManifestResourceNames().Where(n => char.IsDigit(n[0])).Except(done).Order())
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(change)!);
            await db.ExecuteAsync("set xact_abort on; begin transaction;\n" + await reader.ReadToEndAsync()
                + "\ninsert into dbo.changes (name) values (@change); commit;", new { change }, commandTimeout: 300);
        }
    }
}
