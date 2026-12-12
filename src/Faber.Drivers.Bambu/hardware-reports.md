# 拓竹 LAN 硬件字段依据

[H2D 用户的 MQTT 诊断与读数核对](https://github.com/greghesp/ha-bambulab/issues/1238)包含同时观察到的两种喷嘴温度，以及对应的打印机原始字段。[原始诊断文件](https://github.com/user-attachments/files/19945247/config_entry-bambu_lab-01JS3XQ0SN4KQPHKG2NK8QCT3B.2.json)包含四个 AMS。仓库测试只保留两个 AMS 的部件字段，并将两个存在掩码裁剪到这两组。样本没有保留设备标识、用户信息或任务文件名。

| 字段 | 如何解释 |
|---|---|
| `device.nozzle.info[].id` 与 `device.nozzle.exist` | 核对实际存在的头部喷嘴。地址高半字节标为料架的喷嘴暂不映射到打印头。[DevNozzleSystem](https://github.com/bambulab/BambuStudio/blob/2273faba1db5df289d62bb06884547c632bb9768/src/slic3r/GUI/DeviceCore/DevNozzleSystem.cpp) |
| `device.extruder.info[].hnow` 与 `temp` | 前者标识该挤出机当前的喷嘴。后者的低 16 位为当前摄氏温度。整机摘要继续取独立的 `nozzle_temper`。[DevExtruderSystem](https://github.com/bambulab/BambuStudio/blob/2273faba1db5df289d62bb06884547c632bb9768/src/slic3r/GUI/DeviceCore/DevExtruderSystem.cpp) |
| `ams.ams_exist_bits` | 第 0 至 3 位对应常规 AMS 的 ID 0–3，第 4 至 11 位对应 AMS HT 的 ID 128–135。对应位清零时移除该单元和槽位。遇到无法对应的型号或置位时保留部分覆盖。[拓竹 Fleet Hub 技术文档 §4.1.4、§5.3](https://portal.bblmw.cn/fleet-hub/wb76oog4i8k/Bambu%20Fleet%20Hub%20HTTP%20API%20ZH%20v1.0.0.pdf) |
| `ams.ams[].info`、`tray[].id`、`tray_exist_bits` | 十六进制 info 的第 8 至 11 位给出挤出机绑定。直连时可由挤出机追到喷嘴。槽位占用取存在位，材料取该槽位的 `tray_type`。驱动保留未知绑定和未知占用，不为换料器、未验证的单元类型猜测连接。[DevFilaSystem](https://github.com/bambulab/BambuStudio/blob/2273faba1db5df289d62bb06884547c632bb9768/src/slic3r/GUI/DeviceCore/DevFilaSystem.cpp) |

每次查询独立采集。完整报告替换基线，增量按 AMS、槽位、挤出机和喷嘴的设备 ID 合并。仅有增量或掩码与清单冲突时会报告部分覆盖。旧打印机只上报整机喷嘴温度时，读数仍在 `printer status` 返回，不创建虚拟喷嘴。

## 0.1.2 离线机型表

机型 ID、型号别名、子系列、三字符前缀、数字风扇映射和舱体能力取自 Bambu Studio 提交 `58a36385bf78ae1583071c22d962dd5bc1c915c7`。明确的非 FDM 配置仅用于识别机型。风扇映射和舱体能力是配置依据，实际安装、运行模式与读数仍以设备报告为准。[上游机型目录](https://github.com/bambulab/BambuStudio/tree/58a36385bf78ae1583071c22d962dd5bc1c915c7/resources/printers) · [GNU AGPL v3 上游许可](https://github.com/bambulab/BambuStudio/blob/58a36385bf78ae1583071c22d962dd5bc1c915c7/LICENSE)

常规构建使用 [已提交的生成表](BambuModels.g.cs)。更新时检出上游对应提交，从 Faber 仓库根目录运行以下命令。若选用不同提交，将目录和 `--revision` 同步更换，并核对新生成表的差异。

```powershell
python -B scripts/import_bambu_models.py "path/to/BambuStudio/resources/printers" --revision 58a36385bf78ae1583071c22d962dd5bc1c915c7 --output src/Faber.Drivers.Bambu/BambuModels.g.cs
```
