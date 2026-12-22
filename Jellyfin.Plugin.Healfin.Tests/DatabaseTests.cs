using Jellyfin.Plugin.Healfin.Probes;
using Xunit;

namespace Jellyfin.Plugin.Healfin.Tests;

public sealed class DatabaseTests
{
    private const string Db = "/config/data/data/jellyfin.db";

    [Fact]
    public void WritableFiles_AreOk_AndAMissingAnnexIsNoFault()
    {
        var r = DatabaseProbe.Judge(Db, f => f == Db, (_, _) => true); // at rest, -wal and -shm may be absent
        Assert.Equal((Verdict.Ok, true), (r.Status, (bool)r.Data!["writable"]));
    }

    [Fact]
    public void AnAnnexRecreatedByAnotherUser_Fails_AndIsNamed()
    {
        // Case A1: sqlite3 on the host recreated -wal and -shm under its own user; the server can no longer write.
        var r = DatabaseProbe.Judge(Db, _ => true, (path, _) => !path.EndsWith("-wal", StringComparison.Ordinal) && !path.EndsWith("-shm", StringComparison.Ordinal));
        Assert.Equal((Verdict.Fail, "the server cannot write jellyfin.db-wal, jellyfin.db-shm: check the owner of the database files"), (r.Status, r.Reason));
    }

    [Fact]
    public void AFolderWithoutWriteAccess_Fails_TheAnnexesCannotBeCreated()
    {
        var r = DatabaseProbe.Judge(Db, f => f == Db, (path, mode) => path != "/config/data/data" || mode != 3);
        Assert.Equal(Verdict.Fail, r.Status);
        Assert.Contains("its folder", r.Reason, StringComparison.Ordinal);
    }
}
