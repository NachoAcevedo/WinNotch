using System.IO;
using System.Text;
using WinNotch.Services;

namespace PersonalCards;

internal sealed class AgentUsageReader
{
    private sealed record Cached(long Length, DateTime Stamp, AgentUsageSnapshot? Usage);
    private readonly Dictionary<string, Cached> _files = new();
    private FileInfo[] _recent = Array.Empty<FileInfo>();
    private DateTimeOffset _lastDiscovery;
    private const int TailBytes = 256 * 1024;

    public AgentUsageSnapshot? Read(string provider, CancellationToken token)
    {
        var reported = LocalCards.Read<AgentUsageSnapshot>($"usage-{provider}.json");
        if (provider is not ("Codex" or AgentProviders.CodexVsCode)) return reported;
        if (DateTimeOffset.UtcNow - _lastDiscovery >= TimeSpan.FromMinutes(1))
        {
            _recent = Discover();
            _lastDiscovery = DateTimeOffset.UtcNow;
            foreach (string path in _files.Keys.Except(_recent.Select(f => f.FullName)).ToArray()) _files.Remove(path);
        }
        foreach (var file in _recent)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                file.Refresh();
                if (!file.Exists) continue;
                if (!_files.TryGetValue(file.FullName, out var cached) || cached.Length != file.Length || cached.Stamp != file.LastWriteTimeUtc)
                {
                    var usage = ReadTail(file, token) ?? (cached != null && file.Length >= cached.Length ? cached.Usage : null);
                    cached = new(file.Length, file.LastWriteTimeUtc, usage);
                    _files[file.FullName] = cached;
                }
                if (cached.Usage is { } found && (reported == null || found.ReportedAt > reported.ReportedAt)) reported = found;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return reported;
    }

    private static FileInfo[] Discover()
    {
        string codexHome = Environment.GetEnvironmentVariable("CODEX_HOME")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        var root = new DirectoryInfo(Path.Combine(codexHome, "sessions"));
        try
        {
            if (!root.Exists) return Array.Empty<FileInfo>();
            // Standard sessions/YYYY/MM/DD layout: avoid walking the full chat archive on every tick.
            IEnumerable<DirectoryInfo> Recent(DirectoryInfo folder, int count) => folder.EnumerateDirectories()
                .Where(d => d.Name.All(char.IsDigit)).OrderByDescending(d => d.Name).Take(count);
            var days = Recent(root, 2).SelectMany(y => Recent(y, 2)).SelectMany(m => Recent(m, 3));
            return days.SelectMany(d => d.EnumerateFiles("rollout-*.jsonl"))
                .Concat(root.EnumerateFiles("rollout-*.jsonl"))
                .OrderByDescending(f => f.LastWriteTimeUtc).Take(8).ToArray();
        }
        catch (IOException) { return Array.Empty<FileInfo>(); }
        catch (UnauthorizedAccessException) { return Array.Empty<FileInfo>(); }
    }

    private static AgentUsageSnapshot? ReadTail(FileInfo file, CancellationToken token)
    {
        using var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Seek(Math.Max(0, stream.Length - TailBytes), SeekOrigin.Begin);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string text = reader.ReadToEnd();
        AgentUsageSnapshot? latest = null;
        foreach (string line in text.Split('\n'))
        {
            token.ThrowIfCancellationRequested();
            if (!line.Contains("\"rate_limits\"", StringComparison.Ordinal)) continue;
            var usage = AgentUsageParser.Parse(line, new DateTimeOffset(file.LastWriteTimeUtc));
            if (usage != null && (latest == null || usage.ReportedAt >= latest.ReportedAt)) latest = usage;
        }
        return latest;
    }
}
