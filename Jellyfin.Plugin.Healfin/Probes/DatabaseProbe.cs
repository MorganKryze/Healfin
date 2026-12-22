using System.Runtime.InteropServices;
using Jellyfin.Database.Implementations;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.Healfin.Probes;

/// <summary>
/// Can the server still write its database (SPEC §4.8, case A1)? jellyfin.db, its -wal and -shm, and their folder,
/// asked of the kernel with access(W_OK) from the server's own process: an annex recreated by another user (a sqlite3
/// run on the host, a copy) leaves Jellyfin unable to write, silently. Nothing is opened, read or written.
/// Light: every 5 minutes. Linux only; elsewhere off.
/// </summary>
public sealed class DatabaseProbe(IServiceProvider services) : IProbe
{
    private const int WriteOk = 2; // W_OK
    private const int ExecuteOk = 1; // X_OK

    private string? _dbPath;

    public string Id => "database";

    public TimeSpan Cadence => TimeSpan.FromMinutes(5);

    public bool Heavy => false;

    public TimeSpan MaxDuration => TimeSpan.FromSeconds(10);

    /// <summary>Asks the kernel whether this process may access a path in a mode; tests replace it.</summary>
    internal Func<string, int, bool> Access { get; set; } = (path, mode) => NativeAccess(path, mode) == 0;

    public Task<ProbeResult> RunAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux())
        {
            return Task.FromResult(new ProbeResult(Verdict.Off, "not on Linux: file access is not checked"));
        }

        _dbPath ??= DatabasePath();
        return Task.FromResult(Judge(_dbPath, File.Exists, Access));
    }

    public static ProbeResult Judge(string db, Func<string, bool> exists, Func<string, int, bool> access)
    {
        var folder = Path.GetDirectoryName(db) ?? "/";
        var refused = new List<string>();
        if (!access(folder, WriteOk | ExecuteOk))
        {
            refused.Add("its folder"); // the -wal and -shm are created there
        }

        foreach (var (file, label) in new[] { (db, "jellyfin.db"), (db + "-wal", "jellyfin.db-wal"), (db + "-shm", "jellyfin.db-shm") })
        {
            if (exists(file) && !access(file, WriteOk))
            {
                refused.Add(label);
            }
        }

        var data = new Dictionary<string, object> { ["writable"] = refused.Count == 0 };
        return refused.Count == 0
            ? new ProbeResult(Verdict.Ok, "database files writable by the server", data)
            : new ProbeResult(Verdict.Fail, $"the server cannot write {string.Join(", ", refused)}: check the owner of the database files", data);
    }

    // ponytail: DllImport, not LibraryImport, to keep unsafe code off; access(2) has the same signature in glibc and musl.
    [DllImport("libc", EntryPoint = "access")]
    private static extern int NativeAccess([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);

    /// <summary>From the connection string of a context of the server's pooled factory: no connection opened, no query.</summary>
    private string DatabasePath()
    {
        using var context = services.Require<IDbContextFactory<JellyfinDbContext>>().CreateDbContext();
        var source = new SqliteConnectionStringBuilder(context.Database.GetConnectionString()).DataSource;
        // Not a plain file path: nothing to ask the kernel, and a folder of "" would read as a false fail.
        if (string.IsNullOrWhiteSpace(source) || source == ":memory:" || source.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || source.Contains("|DataDirectory|", StringComparison.Ordinal))
        {
            throw new ProbeDisabledException("database is not a plain file path");
        }

        return Path.GetFullPath(source); // relative: resolved from the working directory, as Microsoft.Data.Sqlite does
    }
}
