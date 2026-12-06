using Microsoft.Data.Sqlite;

namespace Fisher.Storage;

/// <summary>
///     fisher#726: which SQLite database a connection string opens, as a key two connection strings share
///     exactly when they open the same one, however each spells it.
/// </summary>
/// <remarks>
///     <para>
///         <see cref="SeparateDatabaseTenancy" /> groups its tenants by this key, which is what fisher#257's
///         shared-file guard is fed from. It grouped by the connection string's text, so
///         <c>Data Source=tenants/acme.db</c> and <c>Data Source=./tenants/acme.db</c> were two files to it,
///         and two tenants writing one file with nothing to tell their rows apart got past the guard.
///     </para>
///     <para>
///         <b>A file</b> is keyed by its full path: the <c>Data Source</c> (a <c>file:</c> URI's path, its
///         query dropped and its escapes decoded, and <c>|DataDirectory|</c> expanded as Microsoft.Data.Sqlite
///         expands it) through <see cref="Path.GetFullPath(string)" />, which resolves a relative path
///         against the current directory as SQLite does and removes <c>.</c> and <c>..</c>. The other
///         options (<c>Pooling</c>, <c>Mode=ReadWrite</c>, a timeout) do not change the file and are not
///         part of the key. The comparison ignores case on Windows only. NTFS can be case-sensitive per
///         directory and APFS per volume, and the key cannot see which, so it takes each platform's
///         default. On macOS, <c>acme.db</c> and <c>ACME.db</c> are two keys even on the default
///         case-insensitive volume. Folding them would merge two real files on a case-sensitive one into
///         one database, which is worse than a guard that misses one spelling. A symbolic link is not
///         followed, for the same reason.
///     </para>
///     <para>
///         <b>A private in-memory database</b> (<c>:memory:</c>, <c>Mode=Memory</c> without a shared cache,
///         or an empty <c>Data Source</c>, which is a private temporary file) is keyed by the whole
///         connection string, as before. Each <see cref="FisherDatabase" /> holds its own, so tenants share
///         one exactly when they are grouped into one database, which is what the same key does.
///     </para>
///     <para>
///         <b>A shared-cache in-memory database</b> (<c>Mode=Memory;Cache=Shared</c>, or a <c>file:</c> URI
///         with <c>mode=memory&amp;cache=shared</c>) is one database per name within the process, so it is
///         keyed by that name, compared exactly as SQLite compares it.
///     </para>
/// </remarks>
internal static class SqliteDatabaseIdentity
{
    internal static string KeyFor(string connectionString)
    {
        SqliteConnectionStringBuilder builder;
        try
        {
            builder = new SqliteConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException)
        {
            // Not Fisher's to refuse here; the FisherDatabase built from it says what is wrong.
            return "text:" + connectionString;
        }

        var dataSource = builder.DataSource ?? string.Empty;
        var memory = builder.Mode == SqliteOpenMode.Memory;
        var sharedCache = builder.Cache == SqliteCacheMode.Shared;

        if (dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            dataSource = ParseUri(dataSource, ref memory, ref sharedCache);
        }

        if (dataSource.Length == 0 || dataSource == ":memory:" || memory)
        {
            // A named database in a shared cache is one per name; anything else is private to the
            // FisherDatabase that opens it.
            return sharedCache && dataSource.Length > 0
                ? "memory:" + dataSource
                : "text:" + connectionString;
        }

        return "file:" + FullPath(dataSource);
    }

    /// <summary>
    ///     Whether two <see cref="FisherDatabase" />s opened over connection strings with this key reach one
    ///     database (fisher#733).
    /// </summary>
    /// <remarks>
    ///     True for a file and for a named shared-cache in-memory database. False for a private in-memory
    ///     database, which each <see cref="FisherDatabase" /> holds for itself, and for a connection string
    ///     that does not parse. <see cref="SeparateDatabaseTenancy" /> does not need this: it builds one
    ///     <see cref="FisherDatabase" /> per key, so tenants with one key share whatever it opens.
    ///     <see cref="DynamicTenancy" /> builds one per key too (fisher#737), except where this is false: there it
    ///     builds one per tenant, so two tenants over <c>:memory:</c> are two databases and share nothing.
    /// </remarks>
    internal static bool IsSharedAcrossDatabases(string key)
        => !key.StartsWith("text:", StringComparison.Ordinal);

    /// <summary>The full path of a file's <c>Data Source</c>, folded to one case where the platform's is.</summary>
    internal static string FullPath(string dataSource)
    {
        if (dataSource.StartsWith("|DataDirectory|", StringComparison.OrdinalIgnoreCase))
        {
            var dataDirectory = AppDomain.CurrentDomain.GetData("DataDirectory") as string;
            if (string.IsNullOrEmpty(dataDirectory))
            {
                dataDirectory = AppContext.BaseDirectory;
            }

            dataSource = Path.Combine(dataDirectory, dataSource["|DataDirectory|".Length..].TrimStart('/', '\\'));
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(dataSource);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            fullPath = dataSource;
        }

        return OperatingSystem.IsWindows() ? fullPath.ToUpperInvariant() : fullPath;
    }

    /// <summary>
    ///     <c>file:path?query#fragment</c>, as SQLite reads it: the path, with <c>mode</c> and <c>cache</c>
    ///     taken from the query.
    /// </summary>
    private static string ParseUri(string uri, ref bool memory, ref bool sharedCache)
    {
        var rest = uri["file:".Length..];

        var fragment = rest.IndexOf('#');
        if (fragment >= 0)
        {
            rest = rest[..fragment];
        }

        var path = rest;
        var queryStart = rest.IndexOf('?');
        if (queryStart >= 0)
        {
            path = rest[..queryStart];
            foreach (var pair in rest[(queryStart + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var equals = pair.IndexOf('=');
                if (equals < 0)
                {
                    continue;
                }

                var name = pair[..equals];
                var value = Uri.UnescapeDataString(pair[(equals + 1)..]);

                if (name == "mode")
                {
                    memory = value == "memory";
                }
                else if (name == "cache")
                {
                    sharedCache = value == "shared";
                }
            }
        }

        // file:///data/acme.db and file://localhost/data/acme.db name /data/acme.db; any other authority is
        // an error to SQLite, and is left in the path for the open to report.
        if (path.StartsWith("//", StringComparison.Ordinal))
        {
            var slash = path.IndexOf('/', 2);
            var authority = slash < 0 ? path[2..] : path[2..slash];
            if (authority.Length == 0 || authority.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                path = slash < 0 ? string.Empty : path[slash..];
            }
        }

        path = Uri.UnescapeDataString(path);

        // file:///C:/data/acme.db on Windows
        if (OperatingSystem.IsWindows() && path.Length > 2 && path[0] == '/' && path[2] == ':')
        {
            path = path[1..];
        }

        return path;
    }
}
