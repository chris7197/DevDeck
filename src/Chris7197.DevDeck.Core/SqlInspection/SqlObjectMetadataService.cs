using System.Data;
using System.Text;
using Microsoft.Data.SqlClient;

namespace chris7197.DevDeck.Core;

internal sealed record SqlObjectMetadata(int Id, string Schema, string Name, string Type, string TypeDescription)
{
    public string QualifiedName => SqlObjectReference.Quote(Schema) + "." + SqlObjectReference.Quote(Name);
}

internal sealed record SqlDependency(string ObjectName, string Relationship, string Detail);

/// <summary>Only fixed, parameterized catalog SELECTs. No user SQL or generated DDL is executed.</summary>
internal sealed class SqlObjectMetadataService
{
    private const int Limit = 500;
    private const int TimeoutSeconds = 15;

    public static async Task<string> CaptureAsync(ResolvedDbFlightConnection target, SqlObjectReference reference,
        bool dependencies, CancellationToken token)
    {
        var builder = new SqlConnectionStringBuilder(target.ConnectionString)
        {
            ApplicationName = "chris7197.DevDeck.SqlInspection",
            PersistSecurityInfo = false
        };
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync(token);
        SqlObjectMetadata obj = await ResolveAsync(connection, reference, token);
        string contents = dependencies
            ? await DependencyReportAsync(connection, obj, token)
            : await ScriptAsync(connection, obj, token);

        token.ThrowIfCancellationRequested();
        string directory = DeveloperReportStore.CreateDirectory("SqlInspection", obj.Name);
        string path = Path.Combine(directory, dependencies ? "Dependencies.txt" : "Definition.sql");
        await File.WriteAllTextAsync(path, contents, new UTF8Encoding(true), token);
        return path;
    }

    private static SqlCommand Command(SqlConnection connection, string sql) =>
        new(sql, connection) { CommandTimeout = TimeoutSeconds };

    private static async Task<SqlObjectMetadata> ResolveAsync(SqlConnection connection, SqlObjectReference reference,
        CancellationToken token)
    {
        const string sql = """
            SELECT TOP (2) o.object_id, s.name AS SchemaName, o.name, o.type, o.type_desc
            FROM sys.objects AS o
            INNER JOIN sys.schemas AS s ON s.schema_id = o.schema_id
            WHERE o.is_ms_shipped = 0
                AND o.type IN ('U', 'V', 'P', 'PC', 'FN', 'IF', 'TF', 'FS', 'FT', 'TR', 'TA', 'SN')
                AND o.name = @name
                AND (@schema IS NULL OR s.name = @schema)
            ORDER BY s.name, o.object_id;
            """;
        await using var cmd = Command(connection, sql);
        cmd.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = reference.Name;
        cmd.Parameters.Add("@schema", SqlDbType.NVarChar, 128).Value = (object?)reference.Schema ?? DBNull.Value;
        await using var reader = await cmd.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token))
            throw new InvalidOperationException($"No visible SQL object named {reference.DisplayName} in the configured database. Check the server/database, schema, spelling and metadata permissions.");
        var obj = new SqlObjectMetadata(reader.GetInt32(0), reader.GetString(1), reader.GetString(2),
            reader.GetString(3).Trim(), reader.GetString(4));
        if (await reader.ReadAsync(token))
            throw new InvalidOperationException($"More than one schema contains {reference.DisplayName}. Select a schema-qualified name (e.g. {obj.QualifiedName}).");
        return obj;
    }

    private static async Task<string> ScriptAsync(SqlConnection connection, SqlObjectMetadata obj, CancellationToken token)
    {
        if (obj.Type is not ("P" or "V" or "FN" or "IF" or "TF" or "TR"))
            throw new InvalidOperationException("Definition scripting supports T-SQL procedures, views, functions and DML triggers. Use Find DB Dependencies for tables, synonyms or CLR objects.");

        const string sql = """
            SELECT definition, uses_ansi_nulls, uses_quoted_identifier
            FROM sys.sql_modules
            WHERE object_id = @id;
            """;
        await using var cmd = Command(connection, sql);
        cmd.Parameters.Add("@id", SqlDbType.Int).Value = obj.Id;
        await using var reader = await cmd.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token) || reader.IsDBNull(0))
            throw new InvalidOperationException("The definition is unavailable (encrypted, changed/dropped, or VIEW DEFINITION permission is missing).");

        // Preserve SQL Server's actual stored definition verbatim, including CREATE/ALTER.
        // Do not format or rewrite its name: sp_rename can leave stale text in sys.sql_modules.
        var output = new StringBuilder();
        output.AppendLine("-- DevDeck: retrieved definition (review; never executed by DevDeck)");
        output.AppendLine("-- Server: " + OneLine(connection.DataSource));
        output.AppendLine("-- Database: " + OneLine(connection.Database));
        output.AppendLine("-- Object: " + OneLine(obj.QualifiedName) + " (" + obj.TypeDescription + ")");
        output.AppendLine("-- Original CREATE/ALTER text may contain a previously renamed object name.");
        output.AppendLine("-- Verify the target and statement before using this script.");
        output.AppendLine();
        output.AppendLine("SET ANSI_NULLS " + (reader.GetBoolean(1) ? "ON" : "OFF"));
        output.AppendLine("GO");
        output.AppendLine("SET QUOTED_IDENTIFIER " + (reader.GetBoolean(2) ? "ON" : "OFF"));
        output.AppendLine("GO");
        output.AppendLine();
        output.Append(reader.GetString(0));
        output.AppendLine();
        output.AppendLine("GO");
        return output.ToString();
    }

    private static async Task<string> DependencyReportAsync(SqlConnection connection, SqlObjectMetadata obj, CancellationToken token)
    {
        // Object-level references, including unresolved/cross-database names in
        // outbound metadata. Never attribute another database's same-name object
        // to the local object. FK and trigger-attachment edges are catalogued
        // separately because not all are present in expression dependencies.
        const string sql = """
            WITH Edges AS (
                SELECT
                    CASE WHEN @incoming = 1
                        THEN QUOTENAME(OBJECT_SCHEMA_NAME(d.referencing_id)) + '.' + QUOTENAME(OBJECT_NAME(d.referencing_id))
                        ELSE COALESCE(QUOTENAME(d.referenced_server_name) + '.', '') +
                             COALESCE(QUOTENAME(d.referenced_database_name) + '.', '') +
                             COALESCE(QUOTENAME(COALESCE(OBJECT_SCHEMA_NAME(r.object_id), d.referenced_schema_name)) + '.', '') +
                             QUOTENAME(COALESCE(r.name, d.referenced_entity_name))
                    END AS ObjectName,
                    CAST('SQL expression' AS nvarchar(32)) AS Relationship,
                    CASE WHEN d.referenced_id IS NULL AND @incoming = 1 THEN 'Possible name match (unbound reference)'
                         WHEN d.referenced_id IS NULL THEN 'Unbound / external reference'
                         WHEN d.is_ambiguous = 1 THEN 'Ambiguous reference'
                         WHEN d.is_caller_dependent = 1 THEN 'Caller-dependent reference'
                         ELSE d.referenced_class_desc END AS Detail
                FROM sys.sql_expression_dependencies AS d
                LEFT JOIN sys.objects AS r ON d.referenced_class = 1 AND r.object_id = d.referenced_id
                WHERE d.referencing_class = 1 AND
                    ((@incoming = 0 AND d.referencing_id = @id) OR
                     (@incoming = 1 AND d.referenced_class = 1 AND
                        (d.referenced_id = @id OR
                         (d.referenced_id IS NULL AND d.referenced_server_name IS NULL AND
                          (d.referenced_database_name IS NULL OR d.referenced_database_name = DB_NAME()) AND
                          d.referenced_schema_name = @schema AND d.referenced_entity_name = @name))))
                UNION ALL
                SELECT QUOTENAME(OBJECT_SCHEMA_NAME(other.object_id)) + '.' + QUOTENAME(other.name),
                    'Foreign key', QUOTENAME(f.name)
                FROM sys.foreign_keys AS f
                JOIN sys.objects AS other ON other.object_id =
                    CASE WHEN @incoming = 1 THEN f.parent_object_id ELSE f.referenced_object_id END
                WHERE (@incoming = 1 AND f.referenced_object_id = @id)
                    OR (@incoming = 0 AND f.parent_object_id = @id)
                UNION ALL
                SELECT QUOTENAME(OBJECT_SCHEMA_NAME(other.object_id)) + '.' + QUOTENAME(other.name),
                    'Trigger attachment', 'DML trigger attached to parent'
                FROM sys.objects AS t
                JOIN sys.objects AS other ON other.object_id =
                    CASE WHEN @incoming = 1 THEN t.object_id ELSE t.parent_object_id END
                WHERE t.type IN ('TR', 'TA') AND
                    ((@incoming = 1 AND t.parent_object_id = @id) OR
                     (@incoming = 0 AND t.object_id = @id))
                UNION ALL
                SELECT sy.base_object_name, 'Synonym target', 'Declared target (not resolved)'
                FROM sys.synonyms AS sy
                WHERE @incoming = 0 AND sy.object_id = @id
            )
            SELECT DISTINCT TOP (501) ObjectName, Relationship, Detail
            FROM Edges
            WHERE ObjectName IS NOT NULL
            ORDER BY ObjectName, Relationship, Detail;
            """;

        async Task<List<SqlDependency>> ReadAsync(bool incoming)
        {
            await using var cmd = Command(connection, sql);
            cmd.Parameters.Add("@id", SqlDbType.Int).Value = obj.Id;
            cmd.Parameters.Add("@schema", SqlDbType.NVarChar, 128).Value = obj.Schema;
            cmd.Parameters.Add("@name", SqlDbType.NVarChar, 128).Value = obj.Name;
            cmd.Parameters.Add("@incoming", SqlDbType.Bit).Value = incoming;
            var rows = new List<SqlDependency>();
            await using var reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                rows.Add(new(reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? "" : reader.GetString(2)));
            return rows;
        }

        var outgoing = await ReadAsync(false);
        var incoming = await ReadAsync(true);
        var output = new StringBuilder();
        output.AppendLine("DEVDECK | DATABASE DEPENDENCIES");
        output.AppendLine(obj.QualifiedName + " (" + obj.TypeDescription + ")");
        output.AppendLine("Server: " + connection.DataSource);
        output.AppendLine("Database: " + connection.Database);
        output.AppendLine("Captured: " + DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"));
        output.AppendLine();
        AppendSection(output, "USES / REFERENCES", outgoing);
        AppendSection(output, "USED BY / REFERENCED BY", incoming);
        output.AppendLine("Scope: direct catalog dependencies in this database, not a recursive dependency tree.");
        output.AppendLine("Dynamic SQL, application code, cross-database inbound callers, unresolved unqualified inbound names and hidden metadata may be missing. Synonym targets are not recursively followed. An empty section does not prove an object is unused.");
        return output.ToString();
    }

    private static void AppendSection(StringBuilder output, string title, List<SqlDependency> rows)
    {
        output.AppendLine(title + " (" + Math.Min(rows.Count, Limit) + (rows.Count > Limit ? "+" : "") + ")");
        output.AppendLine(new string('-', 60));
        if (rows.Count == 0) output.AppendLine("No visible catalog references found.");
        foreach (SqlDependency row in rows.Take(Limit))
            output.AppendLine($"{row.ObjectName}    |    {row.Relationship}    |    {row.Detail}");
        if (rows.Count > Limit) output.AppendLine($"Results limited to the first {Limit} entries.");
        output.AppendLine();
    }

    private static string OneLine(string value) => value.Replace('\r', ' ').Replace('\n', ' ');
}
