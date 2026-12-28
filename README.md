# VPetLLM 插件仓库

给 [VPetLLM](../VPetLLM/)（VPet 桌宠的大语言模型扩展）编写的插件集合。

## 📦 至普通用户

直接下载对应插件目录下的 `.dll` 文件即可使用：

| 插件 | 功能 | 下载路径 |
| --- | --- | --- |
| **DiaryPlugin** | AI 每天回顾互动、自动撰写第一人称日记，支持向量检索与桌面查看 | `DiaryPlugin/plugin/DiaryPlugin.dll` |
| **MoneyManagerPlugin** | 节日里给萝莉斯包红包！ | `MoneyManagerPlugin/plugin/MoneyManagerPlugin.dll` |
| **ReminderPlugin** | 设置定时提醒 | `ReminderPlugin/plugin/ReminderPlugin.dll` |
| **SystemInfoPlugin** | 获取当前操作系统的版本信息 | `SystemInfoPlugin/plugin/SystemInfoPlugin.dll` |
| **ForegroundAppPlugin** | 监视前台应用（含窗口标题）与正在播放的媒体，提供给 AI | `ForegroundAppPlugin/plugin/ForegroundAppPlugin.dll` |
| **AppLauncherPlugin** | 允许 AI 启动应用程序 | `AppLauncherPlugin/plugin/AppLauncherPlugin.dll` |
| **MinecraftVersionPlugin** | 监听并识别我的世界（Java/基岩）版本 | `MinecraftVersionPlugin/plugin/MinecraftVersionPlugin.dll` |
| **MarkdownViewerPlugin** | 在独立窗口中渲染 Markdown 文档 | `MarkdownViewerPlugin/plugin/MarkdownViewerPlugin.dll` |
| **WebSearchPlugin** | 搜索互联网内容或获取网页内容 | `WebSearchPlugin/plugin/WebSearchPlugin.dll` |
| **WeatherPlugin** | 查询中国地区天气信息 | `WeatherPlugin/plugin/WeatherPlugin.dll` |
| **PixivPlugin** | 搜索 Pixiv 图片或获取随机推荐图片 | `PixivPlugin/plugin/PixivPlugin.dll` |
| **StickerPlugin** | 搜索并发送表情包 | `StickerPlugin/plugin/StickerPlugin.dll` |
| **EngramMemoryPlugin** | 本地保留长期记忆，并镜像到 Engram | [安装与配置](EngramMemoryPlugin/README.md) |
| **TerminalPlugin** | 允许 AI 执行终端命令（PowerShell/CMD） | `TerminalPlugin/plugin/TerminalPlugin.dll` |
| **OneBotPlugin** | OneBot 协议插件，收发 QQ 消息（NapCat/Lagrange 等） | `OneBotPlugin/plugin/OneBotPlugin.dll` |
| **WaitPlugin** | 让 AI 等待用户回复一段时间，不阻塞当前回复 | `WaitPlugin/plugin/WaitPlugin.dll` |
| **RemoteChatPlugin** | 远程聊天通道 | `RemoteChatPlugin/plugin/RemoteChatPlugin.dll` |
| **AndroidPhonePlugin** | 让桌宠看图操作安卓模拟器、USB 主屏或虚拟屏。真机需 AndroidPhone 1.12.4 及以上，[安装与权限](AndroidPhonePlugin/README.md) | [AndroidPhonePlugin.dll](AndroidPhonePlugin/plugin/AndroidPhonePlugin.dll) |
| **ExamplePlugin** | 示例插件（开发参考） | `ExamplePlugin/plugin/ExamplePlugin.dll` |

已上架的插件也可以在 VPetLLM 设置 → 插件商店里一键安装。

## 🛠️ 开发者指南

### 文档结构

- **[AGENTS.md](AGENTS.md)** — 写插件前必读：仓库约定、csproj 模板、硬性约束、已知坑、实机验证清单。
- **[docs/interfaces/](docs/interfaces/)** — 按接口拆分的实现文档：

| 文档 | 接口 | 用途 |
| --- | --- | --- |
| [base.md](docs/interfaces/base.md) | `IVPetLLMPlugin` | 基础接口，所有插件必实现 |
| [ai-calling.md](docs/interfaces/ai-calling.md) | `IActionPlugin` | 让 AI 能调用你的插件 |
| [tool-schema.md](docs/interfaces/tool-schema.md) | `IToolSchemaPlugin` | 结构化调用契约（新插件推荐） |
| [config.md](docs/interfaces/config.md) | `IPluginWithData` + `PluginConfigHelper` | 配置管理（SQLite） |
| [ui.md](docs/interfaces/ui.md) | `IPluginTab` / `ILocalizedDescription` | 设置窗口内嵌面板 / 本地化描述 |
| [channel-purpose.md](docs/interfaces/channel-purpose.md) | `IChannelModeProvider` | 注册自定义「渠道用途」 |
| [runtime.md](docs/interfaces/runtime.md) | `IPluginTakeover` / `IProcessingLifecyclePlugin` / `IDynamicInfoPlugin` / `LLMEntry` | 运行时介入、主动发消息、直接调 LLM |

### 最小上手路径

1. 读 [AGENTS.md](AGENTS.md) 和 [docs/interfaces/base.md](docs/interfaces/base.md)
2. 复制 `DiaryPlugin` 的 csproj 作为工程模板（net10.0-windows、单 DLL 约束、SHA 自动更新）
3. 实现接口 + 多语言描述 → `dotnet build -c Release`
4. 更新 `PluginList.json` 上架（详见 [AGENTS.md](AGENTS.md) 的「上架到插件商店」）

---

## 许可证

见 [LICENSE](LICENSE)。
