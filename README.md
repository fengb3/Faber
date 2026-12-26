# Faber

**让 AI Agent 在局域网里查看和控制 3D 打印机。**

Faber 是一款开源命令行工具。配合 [Faber Skill](skills/faber/SKILL.md)，你可以直接问 Agent「哪台打印机空着？」或「这个切片要用的耗材，AMS 里有吗？」

- **拓竹 Bambu Lab X2D** 支持查看进度、相机画面和 AMS 料槽。经你授权，Agent 可以发送切片并启动打印，也可以暂停或继续当前任务。
- **Klipper / Moonraker** 支持只读查询打印进度、温度和工具头状态。

## Installation

打开[纯文本安装指引](https://raw.githubusercontent.com/fengb3/Faber/main/install.txt)，把全文粘给你的 Agent，请它在本机安装 Faber CLI 和 Skill。也可以在终端读取同一份文本。

**Windows · PowerShell**

```powershell
irm https://raw.githubusercontent.com/fengb3/Faber/main/install.txt
```

**macOS · Linux**

```sh
curl -fsSL https://raw.githubusercontent.com/fengb3/Faber/main/install.txt
```

[CLI 手册](docs/cli.md) · [路线图](ROADMAP.md) · [AGPL-3.0-only](LICENSE)
