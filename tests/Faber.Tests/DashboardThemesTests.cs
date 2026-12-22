using System.Text;
using System.Text.Json;
using Faber.Serve;
using Microsoft.AspNetCore.Http;

namespace Faber.Tests;

public sealed class DashboardThemesTests : IDisposable
{
    private const string Css = ":root { --faber-radius: 10px }";
    private const string Package = """
        {"id":"studio","name":"Studio","version":"1.1","interfaceVersion":1,"assets":["assets/nested/paper.png"]}
        """;

    private readonly DirectoryInfo home = Directory.CreateTempSubdirectory("faber-themes-");

    public void Dispose() => home.Delete(recursive: true);

    [Fact]
    public async Task Discovers_live_files_and_only_serves_declared_assets()
    {
        Write("themes/quiet.css", Css);
        Write("themes/studio/theme.json", Package);
        Write("themes/studio/theme.css", Css);
        Write("themes/studio/assets/nested/paper.png", "test-image");
        Write("themes/studio/assets/nested/other.png", "private");
        Write("printers.json", "private");
        Write("custom.css", Css);
        var catalog = await CatalogAsync();
        Assert.Equal(["quiet", "studio"], catalog.Themes.Select(theme => theme.Id), StringComparer.Ordinal);
        Assert.Empty(catalog.Unavailable);
        Assert.Equal("available", catalog.Custom);
        Assert.Equal("assets/nested/paper.png", Assert.Single(catalog.Themes[1].Assets));

        var stylesheet = await RequestAsync("/quiet/theme.css");
        Assert.Equal(Css, stylesheet.Text);
        Assert.Equal("text/css; charset=utf-8", stylesheet.Type);
        Assert.Equal(Css, (await RequestAsync("/custom.css")).Text);
        var asset = await RequestAsync("/studio/assets/nested/paper.png");
        Assert.Equal("image/png", asset.Type);
        Assert.Equal("test-image", asset.Text);
        Assert.Equal(asset, await RequestAsync("/studio/rev-browser-1/assets/nested/paper.png"));
        Assert.Equal(Css, (await RequestAsync("/studio/rev-browser-1/theme.css")).Text);
        var head = await RequestAsync("/studio/assets/nested/paper.png", "HEAD");
        Assert.Equal(asset.Length, head.Length);
        Assert.Empty(head.Text);
        Assert.Equal(405, (await RequestAsync("/catalog", "POST")).Status);

        foreach (string path in new[] { "/studio/theme.json", "/studio/assets/nested/other.png",
            "/studio/assets/nested/../../../printers.json", "/studio/assets/nested/paper.png/..", "/printers.json" })
            Assert.Equal(404, (await RequestAsync(path)).Status);

        File.Delete(Path.Combine(home.FullName, "themes", "studio", "assets", "nested", "paper.png"));
        Assert.Equal(["studio"], (await CatalogAsync()).Unavailable);
        Assert.Equal(404, (await RequestAsync("/studio/theme.css")).Status);
        Assert.Equal(200, (await RequestAsync("/quiet/theme.css")).Status);
    }

    [Theory]
    [InlineData(":root { color: red")]
    [InlineData("/* incomplete")]
    [InlineData("broken text")]
    [InlineData("@IMPORT '/dashboard.css'; :root { color:red }")]
    [InlineData("@\\69mport '/dashboard.css'; :root { color:red }")]
    [InlineData("body { background-image:url(assets/unlisted.png) }")]
    public async Task Unavailable_files_and_collisions_leave_other_choices_available(string broken)
    {
        Write("themes/good.css", Css);
        Write("themes/broken.css", broken);
        Write("themes/collision.css", Css);
        Write("themes/collision/theme.css", Css);
        Write("themes/invalid/theme.json", """{"id":"invalid","name":"Next","version":"2","interfaceVersion":2}""");
        Write("themes/invalid/theme.css", Css);
        Write("custom.css", broken);
        var catalog = await CatalogAsync();
        Assert.Equal("good", Assert.Single(catalog.Themes).Id);
        Assert.Equal(["broken", "collision", "invalid"], catalog.Unavailable);
        Assert.Equal("unavailable", catalog.Custom);
        Assert.Equal(404, (await RequestAsync("/collision/theme.css")).Status);
        Assert.Equal(404, (await RequestAsync("/custom.css")).Status);
    }

    [Fact]
    public async Task Blocks_linked_theme_files_and_directories_on_unix()
    {
        if (OperatingSystem.IsWindows()) return;
        Write("unrelated/theme.json", Package);
        Write("unrelated/theme.css", Css);
        Write("elsewhere.png", "private");
        Write("themes/studio/theme.json", Package);
        Write("themes/studio/theme.css", Css);
        Directory.CreateDirectory(Path.Combine(home.FullName, "themes/studio/assets/nested"));
        Directory.CreateSymbolicLink(Path.Combine(home.FullName, "themes/linked"), Path.Combine(home.FullName, "unrelated"));
        File.CreateSymbolicLink(Path.Combine(home.FullName, "themes/studio/assets/nested/paper.png"),
            Path.Combine(home.FullName, "elsewhere.png"));
        File.CreateSymbolicLink(Path.Combine(home.FullName, "themes/single.css"), Path.Combine(home.FullName, "unrelated/theme.css"));
        Assert.Equal(["linked", "single", "studio"], (await CatalogAsync()).Unavailable);
        Assert.Equal(404, (await RequestAsync("/studio/assets/nested/paper.png")).Status);
        Assert.Equal(404, (await RequestAsync("/linked/theme.css")).Status);
        Assert.Equal(404, (await RequestAsync("/single/theme.css")).Status);
    }

    private async Task<ThemeCatalog> CatalogAsync() =>
        JsonSerializer.Deserialize((await RequestAsync("/catalog")).Text, ThemeJson.Default.ThemeCatalog)!;

    private void Write(string name, string content)
    {
        string path = Path.Combine(home.FullName, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private async Task<(int Status, string Text, string? Type, long? Length)> RequestAsync(string path, string method = "GET")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = DashboardThemes.Route + path;
        using var body = new MemoryStream();
        context.Response.Body = body;
        await new DashboardThemes(home.FullName).WriteAsync(context);
        Assert.Equal("nosniff", context.Response.Headers.XContentTypeOptions);
        Assert.Equal("same-origin", context.Response.Headers["Cross-Origin-Resource-Policy"]);
        return (context.Response.StatusCode, Encoding.UTF8.GetString(body.ToArray()), context.Response.ContentType,
            context.Response.ContentLength);
    }
}
