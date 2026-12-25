using Hub;
using Hub.Dedup;

namespace Hub.Tests.Dedup;

public sealed class UpdaterTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("dedup").FullName;
    private string F(string name) => Path.Combine(_dir, name);
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public async Task UpdateIsCheckedAndDownloaded()
    {
        var port = 20000 + Random.Shared.Next(20000);
        using var http = new System.Net.HttpListener { Prefixes = { $"http://127.0.0.1:{port}/" } };
        http.Start();
        byte[] exe = [1, 2, 3];
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(exe));
        var json = "";
        _ = Task.Run(async () =>
        {
            while (http.IsListening)
            {
                var c = await http.GetContextAsync();
                await c.Response.OutputStream.WriteAsync(c.Request.RawUrl == "/update.json" ? System.Text.Encoding.UTF8.GetBytes(json) : exe);
                c.Response.Close();
            }
        });
        var u = new Updater($"http://127.0.0.1:{port}/", new(1, 0, 9));
        json = $$"""{"version":"1.0.10","file":"a.exe","sha256":"{{sha}}"}""";
        var found = await u.Check();
        await u.Download(found!, F("new.exe"));
        Assert.Equal(exe, File.ReadAllBytes(F("new.exe")));
        await Assert.ThrowsAsync<InvalidDataException>(() => u.Download(found! with { Sha256 = "00" }, F("bad.exe")));
        Assert.False(File.Exists(F("bad.exe")));
        json = json.Replace("1.0.10", "1.0.9");
        Assert.Null(await u.Check());
        json = """{"version":"2.0","file":"../a.exe","sha256":""}""";
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(u.Check);

        File.WriteAllText(F("app.exe"), "старая");
        Updater.Replace(F("new.exe"), F("app.exe"), F("old.exe"));
        Assert.Equal(exe, File.ReadAllBytes(F("app.exe")));
        Assert.Equal("старая", File.ReadAllText(F("old.exe")));
    }
}
