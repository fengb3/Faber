using System.Text.Json;
using SuperCli.Attributes;
using SuperCli.Exceptions;

namespace Faber;

/// <summary>发现、安装和管理本机原生插件。</summary>
[Command("plugin")]
internal partial class PluginCommands
{
    private readonly TextWriter output = Console.Out;

    /// <summary>列出本机已安装的插件及来源。</summary>
    [Command("list")]
    public int List() => Run("list", PluginStore.List);

    /// <summary>查看生效源、保存自定义源或恢复默认源。</summary>
    /// <param name="location">本机清单路径或可信 HTTPS 静态清单地址。</param>
    /// <param name="sha256">可选的清单 SHA-256 固定值，通过可信渠道取得。</param>
    /// <param name="reset">清除已保存的插件源与摘要，环境变量仍然优先。</param>
    [Command("source")]
    public Task<int> Source([Argument] string? location = null, string? sha256 = null, bool reset = false) =>
        ExecuteAsync("source", () => Task.FromResult(new PluginResult("source", [], null, PluginSourceSettings.Configure(location, sha256, reset))));

    /// <summary>从可信清单查找当前平台可用的插件。</summary>
    /// <param name="preview">允许选择预发布版本。</param>
    /// <param name="offline">只使用本机清单，禁止访问网络。</param>
    /// <param name="source">可选的清单路径或 HTTPS 地址，覆盖默认源。</param>
    /// <param name="driver">用 driver/via 驱动标识筛选。</param>
    /// <param name="id">按插件短名精确查找。</param>
    [Command("search")]
    public Task<int> Search(CancellationToken cancellationToken, [Argument] string? id = null, string? source = null,
        string? driver = null, bool preview = false, bool offline = false) =>
        RunAsync("search", async () => (await PluginSource.OpenAsync(source, cancellationToken, preview: preview, offline: offline))
            .Search(driver, id));

    /// <summary>从可信清单安装插件，或安装指定版本。</summary>
    /// <param name="id">清单中的插件短名。</param>
    /// <param name="preview">允许选择预发布版本。</param>
    /// <param name="offline">只使用本机清单，禁止访问网络。</param>
    /// <param name="source">可选的清单路径或 HTTPS 地址，覆盖默认源。</param>
    /// <param name="version">三段数字版本，预览版可带 -rc.1 后缀。</param>
    [Command("install")]
    public Task<int> Install([Argument] string id, CancellationToken cancellationToken, string? source = null,
        string? version = null, bool preview = false, bool offline = false) =>
        RunAsync("install", () => PluginStore.InstallAsync(id, source, version, update: false, cancellationToken,
            preview: preview, offline: offline));

    /// <summary>从可信清单更新已管理的插件。</summary>
    /// <param name="id">已管理的插件短名。</param>
    /// <param name="preview">允许选择预发布版本。</param>
    /// <param name="offline">只使用本机清单，禁止访问网络。</param>
    /// <param name="source">可选的清单路径或 HTTPS 地址，覆盖默认源。</param>
    [Command("update")]
    public Task<int> Update([Argument] string id, CancellationToken cancellationToken, string? source = null,
        bool preview = false, bool offline = false) =>
        RunAsync("update", () => PluginStore.InstallAsync(id, source, version: null, update: true, cancellationToken,
            preview: preview, offline: offline));

    /// <summary>卸载由安装命令管理的插件，保留登记和凭据。</summary>
    /// <param name="id">已管理的插件短名。</param>
    [Command("uninstall")]
    public int Uninstall([Argument] string id) => Run("uninstall", () => PluginStore.Uninstall(id));

    internal static string[] WithoutOutputOption(string[] args)
    {
        var route = new List<string>(args.Length);
        int index = 0;
        while (index < args.Length)
        {
            string arg = args[index++];
            if (arg == "--output")
                index++;
            else
                route.Add(arg);
        }

        return [.. route];
    }

    private int Run(string action, Func<PluginItem[]> operation) =>
        RunAsync(action, () => Task.FromResult(operation())).GetAwaiter().GetResult();

    private Task<int> RunAsync(string action, Func<Task<PluginItem[]>> operation) =>
        ExecuteAsync(action, async () => new(action, await operation(), null));

    private async Task<int> ExecuteAsync(string action, Func<Task<PluginResult>> operation)
    {
        try
        {
            Write(await operation());
            return 0;
        }
        catch (PluginInstallException ex)
        {
            Write(new(action, [], new(ex.Code, ex.Message)));
            return 1;
        }
        catch (OperationCanceledException)
        {
            Write(new(action, [], new("cancelled", "插件操作已取消。")));
            return 130;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException or KeyNotFoundException
            or PluginConfigurationException)
        {
            Write(new(action, [], new("invalid_plugin", ex.Message)));
            return 1;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or NotSupportedException)
        {
            Write(new(action, [], new("local_io", ex.Message)));
            return 1;
        }
    }

    private void Write(PluginResult result) =>
        output.WriteLine(JsonSerializer.Serialize(result, PluginJson.Default.PluginResult));
}
