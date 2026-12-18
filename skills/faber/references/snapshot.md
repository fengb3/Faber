# 取一帧看现场

仅在用户要求查看画面、确认设备和本地保存位置后取帧。先查 `faber printer inspect --printerName demo --section cameras`，按 `faber.camera` 的 `current`、`available`、`snapshot` 和 `reason` 核实权限与当前源。使用完整镜头实体 ID。只在允许驱动选镜头时省略 ID。受限、无匹配或有歧义时说明原因，不自行切源、开启实况或修改网络设置。

## 本地转换

需要可信 PATH 中的 Faber、FFmpeg（H.264 解码、PNG 编码）和 Node.js 22+。找不到工具先报告缺项，不自动安装。脚本路径相对于本 Skill 根目录。选择用户允许的本地私有目录和全新文件名，避开同步盘及网络共享。下例的别名和镜头仅为示意。

```bash
bash scripts/snapshot.sh 'demo' './new frame.png' 'cameras/4'
```

```powershell
& ./scripts/snapshot.ps1 -PrinterName 'demo' -OutputPath './new frame.png' -Camera 'cameras/4'
```

[Bash](../scripts/snapshot.sh) 和 [PowerShell](../scripts/snapshot.ps1) 都用[本地转换程序](../scripts/snapshot.mjs)执行 `faber printer camera snapshot --printerName demo --camera cameras/4`。原始输出是单个 H.264 Annex B 访问单元，没有采集时间。不要通过旧 PowerShell 的管道或重定向传二进制。若 Windows 只有 npm 的 `faber.cmd`，脚本按官方包布局核对版本，直接运行匹配的原生程序。非标准启动器请改用可信原生包目录。

取帧和解码分别默认限时 30 秒，可用 `FABER_SNAPSHOT_TIMEOUT_MS` 设置每步毫秒数（1 至 120000）。仅在退出码为 0 且本次生成的新 PNG 可读时使用它。记录请求前后时间和镜头。失败就报告无新图，不找旧图代替。不要输出帧内容、外传图片或把图片交给远端识别。没有本地查看能力就只报告保存结果。

## 观察与判断

关联当前任务时，在截图前后查同机状态。说明拍摄窗口、任务是否连续、清晰度、曝光、遮挡、视野和能直接看到的现象。画面过期、换单、细节不足或看不到关键区域时，明确无法判断。单帧不能证明持续正常或已经失败。需要更多证据时建议现场查看或经允许再次取帧。

发现疑似翘边、堆料等只报告证据和建议。无明确授权不干预。0.1 不运行后台监看、条件触发或自动暂停。用户此刻明确要求暂停时，按[任务指南](jobs.md)重新核对同一任务。
