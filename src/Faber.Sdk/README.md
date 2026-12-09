# Faber.Sdk

本包提供 Faber 打印机驱动的公共接口和组件类型。驱动插件同时引用 `SuperCli.PluginSdk` 0.2.2，按宿主的运行时标识（RID）发布为 Native AOT 原生库。

实现 `IPrinterDriver`，通过 `CheckConnection` 离线校验登记参数，通过 `ReadAsync` 返回一次观测。在插件服务注册入口导入 `ICurrentPrinter`，将驱动以 `driver/via` 为 key 导出。品牌命令和驱动服务可以解析同一个 scoped 协议客户端。在实际查询时以该 key 调用 `GetTarget`，需要凭据时再调用 `ReadCredential`。

驱动只在需要连接设备时读取凭据。异常消息、命令输出、日志和组件载荷中都不能包含访问码、API Key 或认证报文。原生插件与宿主同权限运行，用户应只安装信任的包。

```csharp
using Faber.Sdk;

var snapshot = new SnapshotBuilder(DateTimeOffset.UtcNow.ToString("O"));
snapshot.SetCoverage("toolheads", "partial");
var head = snapshot.Root.AddChild("head-0", FaberComponents.Toolhead);
var nozzle = head.AddChild("nozzle-left", FaberComponents.Nozzle);
nozzle.Add(FaberComponents.Temperature, new Temperature(215));
PrinterObservation observation = snapshot.Build();
```

`ReadAsync` 为每个请求的范围返回 `complete`、`partial` 或 `unsupported`。通用 `status` 在根实体上使用 `FaberComponents.PrintStatus`。插件自定义组件应使用自己的命名空间、正整数版本和源生成的 `JsonTypeInfo<T>`。载荷必须是 JSON 对象。
