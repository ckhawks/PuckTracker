using System.Text.Json;
using System.Text.RegularExpressions;
using SteamKit2;

// =============================================================================
// Game version, read from Steam
// =============================================================================
// Since b1572 the master rejects an auth whose `version` is not the current game build
// ("Game outdated"). Nothing in the master protocol says which version it wants, so this
// reads it the way the game itself gets it: from Puck_Data/globalgamemanagers in the
// public Steam depot. Each scan checks the public branch's build id (one cheap PICS
// request) and only downloads the file when that id changes. The b1692 update cost about
// 3 hours of data while the version was hardcoded.
class GameVersion
{
    private readonly SteamClient _client;
    private readonly SteamApps _apps;
    private readonly uint _appId;
    private readonly string _cachePath = Path.Combine(AppContext.BaseDirectory, "game_version.json");

    // Steam build id the current Version was read from. Null until a download succeeds, so a
    // failed download is retried on the next scan instead of being remembered as done.
    private string? _buildId;

    public ushort Version { get; private set; }
    public string Label => $"b{Version}";

    public GameVersion(SteamClient client, SteamApps apps, uint appId, ushort fallback)
    {
        _client = client;
        _apps = apps;
        _appId = appId;
        Version = fallback;

        var cached = LoadCache();
        if (cached != null)
        {
            _buildId = cached.BuildId;
            Version = cached.Version;
        }
    }

    // Returns true when Version changed, so the caller can reconnect with the new one.
    // Never throws: on any failure the current Version stays in use and the next call retries.
    public async Task<bool> Refresh()
    {
        try
        {
            var info = await GetAppInfo();
            if (info == null) return false;

            var buildId = info["depots"]["branches"]["public"]["buildid"].Value;
            if (buildId == null)
            {
                Console.Error.WriteLine("[version] Steam app info has no public build id");
                return false;
            }
            if (buildId == _buildId) return false;

            Console.WriteLine($"[version] Steam public build is {buildId} (last read: {_buildId ?? "none"}), downloading globalgamemanagers...");
            var file = await DownloadGlobalGameManagers(info);
            if (file == null) return false;

            var version = ParseBundleVersion(file);
            if (version == null)
            {
                Console.Error.WriteLine("[version] Could not find the bundle version in globalgamemanagers");
                return false;
            }

            var changed = version.Value != Version;
            Console.WriteLine(changed
                ? $"[version] Game version changed: b{Version} -> b{version.Value}"
                : $"[version] Game version is still b{Version}");
            Version = version.Value;
            _buildId = buildId;
            SaveCache(new CachedVersion { BuildId = buildId, Version = Version });
            return changed;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[version] Refresh failed, keeping b{Version}: {ex.Message}");
            return false;
        }
    }

    private async Task<KeyValue?> GetAppInfo()
    {
        var tokens = await _apps.PICSGetAccessTokens(_appId, null);
        tokens.AppTokens.TryGetValue(_appId, out var token);

        var result = await _apps.PICSGetProductInfo(new SteamApps.PICSRequest(_appId, token), null);
        var app = result.Results?
            .SelectMany(r => r.Apps)
            .Where(a => a.Key == _appId)
            .Select(a => a.Value)
            .FirstOrDefault();
        if (app == null)
            Console.Error.WriteLine("[version] Steam returned no app info for Puck");
        return app?.KeyValues;
    }

    private async Task<byte[]?> DownloadGlobalGameManagers(KeyValue info)
    {
        var content = _client.GetHandler<SteamContent>()!;
        var servers = (await content.GetServersForSteamPipe())
            .Where(s => s.Type is "SteamCache" or "CDN")
            .OrderBy(s => s.WeightedLoad)
            .Take(3)
            .ToList();
        if (servers.Count == 0)
        {
            Console.Error.WriteLine("[version] Steam returned no content servers");
            return null;
        }

        using var cdn = new SteamKit2.CDN.Client(_client);

        // Every platform depot ships the same Puck_Data, so take the first one that has the file.
        foreach (var depot in info["depots"].Children)
        {
            if (!uint.TryParse(depot.Name, out var depotId)) continue;

            // Newer app info nests the manifest id under "gid"; older info has it as the value.
            var publicManifest = depot["manifests"]["public"];
            var gid = publicManifest["gid"].Value ?? publicManifest.Value;
            if (!ulong.TryParse(gid, out var manifestId)) continue;

            var key = await _apps.GetDepotDecryptionKey(depotId, _appId);
            if (key.Result != EResult.OK)
            {
                Console.Error.WriteLine($"[version] No decryption key for depot {depotId}: {key.Result}");
                continue;
            }

            var requestCode = await content.GetManifestRequestCode(depotId, _appId, manifestId, "public");

            foreach (var server in servers)
            {
                try
                {
                    var manifest = await cdn.DownloadManifestAsync(depotId, manifestId, requestCode, server, key.DepotKey);
                    if (manifest.FilenamesEncrypted)
                        manifest.DecryptFilenames(key.DepotKey);

                    var file = manifest.Files?.FirstOrDefault(f =>
                        f.FileName.Replace('\\', '/').EndsWith("Puck_Data/globalgamemanagers", StringComparison.OrdinalIgnoreCase));
                    if (file == null) break; // this depot does not carry it, try the next depot

                    var data = new byte[file.TotalSize];
                    foreach (var chunk in file.Chunks)
                    {
                        var buffer = new byte[chunk.UncompressedLength];
                        var written = await cdn.DownloadDepotChunkAsync(depotId, chunk, server, buffer, key.DepotKey);
                        Array.Copy(buffer, 0, data, (long)chunk.Offset, written);
                    }
                    Console.WriteLine($"[version] Downloaded {file.FileName} ({data.Length} bytes) from depot {depotId}");
                    return data;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"[version] Depot {depotId} via {server.Host} failed: {ex.Message}");
                }
            }
        }

        Console.Error.WriteLine("[version] No depot had Puck_Data/globalgamemanagers");
        return null;
    }

    // PlayerSettings stores its strings as a 4-byte little-endian length, the bytes, then
    // padding to a 4-byte boundary. The bundle version is the first numeric one with at least
    // three leading digits ("1572.4" in b1572, plain "1692" in b1692); the "1.0" strings
    // stored just before it do not match. The master wants only the major part.
    public static ushort? ParseBundleVersion(byte[] data)
    {
        var pattern = new Regex(@"^(\d{3,5})(\.\d+)*$");
        for (var i = 0; i + 4 <= data.Length; i += 4)
        {
            var length = BitConverter.ToInt32(data, i);
            if (length < 3 || length > 16 || i + 4 + length > data.Length) continue;

            var text = System.Text.Encoding.ASCII.GetString(data, i + 4, length);
            var match = pattern.Match(text);
            if (match.Success && ushort.TryParse(match.Groups[1].Value, out var major))
                return major;
        }
        return null;
    }

    private CachedVersion? LoadCache()
    {
        try
        {
            return File.Exists(_cachePath)
                ? JsonSerializer.Deserialize<CachedVersion>(File.ReadAllText(_cachePath))
                : null;
        }
        catch { return null; }
    }

    private void SaveCache(CachedVersion cached)
    {
        try { File.WriteAllText(_cachePath, JsonSerializer.Serialize(cached)); }
        catch (Exception ex) { Console.Error.WriteLine($"[version] Could not save {_cachePath}: {ex.Message}"); }
    }

    private class CachedVersion
    {
        public string BuildId { get; set; } = "";
        public ushort Version { get; set; }
    }
}
