using System.Buffers.Binary;
using System.Text;
using Serve100.Game;
using Serve100.Host;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static partial class LocalGuildTests
{
    private static IEnumerable<(string, Func<Task>)> GuildExtensionCases()
    {
        yield return ("110CN B501 guild unrecognized file fields cannot be overwritten", () => SnapshotOpen(true));
        yield return ("110CN B501 guild known version one file survives reopening", () => SnapshotOpen(false));
    }

    private sealed class GuildFiles : IDisposable
    {
        private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("guild-extension-");
        public string FileName => Path.Combine(_folder.FullName, "state.json");
        public void Dispose() => _folder.Delete(recursive: true);
    }

    private static Task SnapshotOpen(bool unknown)
    {
        using var files = new GuildFiles();
        string json = """{"Version":1,"Guilds":{"7":{"GuildId":7,"PublicFunds":123}}}""";
        if (unknown) json = json.Replace("PublicFunds", "UnrecognizedBalance");
        File.WriteAllText(files.FileName, json, Encoding.UTF8);
        if (unknown)
        {
            Check.Throws<InvalidDataException>(() => _ = new Client110GuildStateStore(files.FileName));
            Check.Equal(json, File.ReadAllText(files.FileName));
        }
        else
        {
            new Client110GuildStateStore(files.FileName).Mutate(7, GuildNow, row => row.PublicFunds++);
            Check.Equal(124u, new Client110GuildStateStore(files.FileName).Read(7, GuildNow, row => row.PublicFunds));
        }
        return Task.CompletedTask;
    }
}
