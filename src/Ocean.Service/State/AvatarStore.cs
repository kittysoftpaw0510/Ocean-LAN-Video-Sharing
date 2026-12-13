using Ocean.Core;
using Ocean.Core.Protocol;
using Ocean.Service.Catalog;

namespace Ocean.Service.State;

/// <summary>
/// This PC's user picture (<c>avatar.jpg</c> in the data folder; the app crops and scales it). Other PCs learn its
/// fingerprint from my catalog (<see cref="CatalogDto.Avatar"/>; a change bumps the catalog) and fetch the picture
/// once per change from <c>GET /p/avatar</c>.
/// </summary>
public sealed class AvatarStore
{
    private readonly CatalogService _catalog;
    private readonly ILogger<AvatarStore> _log;
    private readonly string _path = Path.Combine(OceanDefaults.DataDir, "avatar.jpg");
    private readonly object _lock = new();

    public AvatarStore(CatalogService catalog, ILogger<AvatarStore> log)
    {
        _catalog = catalog; _log = log;
        try
        {
            if (File.Exists(_path) && File.ReadAllBytes(_path) is var bytes && AvatarLimits.LooksRight(bytes)) Hash = AvatarLimits.Hash(bytes);
        }
        catch (Exception ex) { _log.LogDebug(ex, "avatar not read"); }
        catalog.AvatarLookup = () => Hash;
    }

    /// <summary>The picture's fingerprint; null when there is none.</summary>
    public string? Hash { get; private set; }

    /// <summary>Where the picture is, when there is one.</summary>
    public string? FilePath => Hash is null ? null : _path;

    /// <summary>A new picture; false when it isn't one (or couldn't be saved).</summary>
    public bool Set(byte[] bytes)
    {
        if (!AvatarLimits.LooksRight(bytes)) return false;
        var hash = AvatarLimits.Hash(bytes);
        lock (_lock)
        {
            if (hash == Hash) return true;
            try
            {
                var tmp = _path + ".tmp";
                File.WriteAllBytes(tmp, bytes);
                File.Move(tmp, _path, overwrite: true);
            }
            catch (Exception ex) { _log.LogWarning(ex, "avatar not saved"); return false; }
            Hash = hash;
        }
        _log.LogInformation("picture set ({Bytes} bytes)", bytes.Length);
        _catalog.NotifyAvatarChanged();
        return true;
    }

    public void Clear()
    {
        lock (_lock)
        {
            if (Hash is null) return;
            try { File.Delete(_path); } catch (Exception ex) { _log.LogDebug(ex, "avatar not deleted"); }
            Hash = null;
        }
        _log.LogInformation("picture removed");
        _catalog.NotifyAvatarChanged();
    }
}
