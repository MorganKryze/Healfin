using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.Healfin.Store;

namespace Jellyfin.Plugin.Healfin.Probes;

/// <summary>
/// The plateau rule (SPEC §3.3): a new reading is only concluded after three identical readings in a row. The last
/// concluded reading is kept in healfin.db, so unchanged data concludes at once after a restart.
/// </summary>
public sealed class Plateau(ProbeStore? store, string probe)
{
    public const int Needed = 3;

    private string? _last;
    private string? _concluded;
    private bool _loaded;

    public int Readings { get; private set; }

    /// <summary>True while a change waits for its plateau: the probe re-measures every 5 minutes, outside the night window too.</summary>
    public bool Settling { get; private set; }

    /// <summary>Records a reading; returns true when it may be concluded. A reading that needs no plateau (e.g. nothing wrong) concludes at once.</summary>
    public bool Observe(string signature, bool needsPlateau = true)
    {
        if (!_loaded)
        {
            _concluded = store?.Concluded(probe);
            _loaded = true;
        }

        // Hashed: a watched signature lists every (user, series) and can weigh hundreds of kilobytes.
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signature)));
        Readings = hash == _last ? Readings + 1 : 1;
        _last = hash;
        Settling = needsPlateau && hash != _concluded && Readings < Needed;
        if (!Settling && hash != _concluded)
        {
            _concluded = hash;
            store?.SaveConcluded(probe, hash);
        }

        return !Settling;
    }
}
