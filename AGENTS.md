# VPetLLM 插件仓库 — Agent 开发指南

写给在本仓库写插件的 agent。README.md 面向人类（索引 + 用户下载表），接口细节都在 [docs/interfaces/](docs/interfaces/)，这里只交代约定、坑和验收标准。

## 仓库结构

```
VPetLLM_Plugin/
├── README.md            # 索引：插件一览 + 指向 docs/ 的链接（人类入口，不写实现细节）
├── AGENTS.md            # 本文件：agent 交代
├── PluginList.json      # 插件商店清单（上架走这里，见下）
├── Update-PluginSHA.ps1 # 更新清单里的 SHA256（别手填）
├── UpdateSHA_Helper/    # SHA 更新工具的辅助构建项目
├── docs/
│   ├── interfaces/      # 分接口文档（每个接口一篇，写实现细节、坑、参考实现）
│   │   ├── base.md              # IVPetLLMPlugin（必读）
│   │   ├── ai-calling.md        # IActionPlugin + AI 调用机制
│   │   ├── tool-schema.md       # IToolSchemaPlugin 结构化契约（新插件推荐）
│   │   ├── config.md            # PluginConfigHelper 配置管理
│   │   ├── ui.md                # IPluginTab / ILocalizedDescription / 设置窗口
│   │   ├── channel-purpose.md   # IChannelModeProvider 渠道用途注册
│   │   └── runtime.md           # IPluginTakeover / IProcessingLifecycle / 主动发消息 / LLMEntry
│   └── （规划中的新文档也放 docs/，按主题建子目录）
└── <PluginName>/        # 一个插件一个目录，见下
```

## 写新插件的工作流

1. **先读** [docs/interfaces/base.md](docs/interfaces/base.md)（IVPetLLMPlugin 是必实现的）和 [docs/interfaces/ai-calling.md](docs/interfaces/ai-calling.md)（AI 怎么调用插件）。
2. **照抄最新模板**：以 `DiaryPlugin/` 的 csproj 为准（net10.0-windows、单 DLL 约束、UpdateSHA Target 都是最新的）。`ExamplePlugin` 是最简参考但 csproj 还是老 net8.0 配置，别照抄它的工程配置。
3. 决定调用契约：**新插件一律实现 `IToolSchemaPlugin`**（结构化签名，模型解析准确率高），见 [tool-schema.md](docs/interfaces/tool-schema.md)。老式 `Parameters`+`Examples` 只在维护旧插件时保留。
4. 写代码 → 构建（见下）→ 在宿主里实机验证 AI 调用 → 更新 PluginList.json（构建自动写 SHA）。
5. 需要示例可参考 `ExamplePlugin`（最简）、`ReminderPlugin`（IToolSchemaPlugin 带参数解析）、`DiaryPlugin`（IChannelModeProvider + IPluginTab + PluginConfigHelper + 多语言）。

## 硬性约束（违反会直接装不上或出问题）

1. **单 DLL 发布**：插件目录里只能有一个插件 DLL。NuGet 依赖（Newtonsoft.Json、Microsoft.Data.Sqlite 等）**不随插件发布**——宿主进程里已经加载的依赖直接 `<Reference>` 宿主 `3000_VPetLLM/plugin/` 下的 DLL 并设 `Private=false`（模板见 DiaryPlugin.csproj）。宿主**没有** Newtonsoft.Json 的独立副本供插件私有复制，别 `Private=true`。
2. **csproj 模板**：`net10.0-windows` + `UseWPF`；`VPet-Simulator.Windows.Interface` NuGet 1.1.0.50；宿主引用 `..\..\VPetLLM\3000_VPetLLM\plugin\VPetLLM.dll`。
3. **命名空间遮蔽**：插件接口一律写全别名或完整命名空间（`using VPetLLM.Core.Abstractions.Interfaces.Plugin;`）。裸写 `IActionPlugin` 等名字有撞上旧残留接口的风险。
4. **配置用 PluginConfigHelper**（SQLite，见 [config.md](docs/interfaces/config.md)），不要手写 JSON 文件。配置名与插件目录名一致。
5. **Description/TabTitle/GetCustomModes 的 DisplayName 都要多语言**：按 `_vpetLLM.Settings.Language`（ja / zh-hans / zh-hant / en，default en）。`GetToolSchema` 也按语言返回（纯函数，不连网不起线程）。
6. **日志走 `VPetLLM.Utils.Logger.Log()` 或 `_vpetLLM.Log()`**，不要 Console.WriteLine（宿主不是控制台程序，输出会丢）。
7. **线程**：宿主在线程池构造插件，早于读存档建主界面——碰宿主引用的初始化放 `Initialize()`；UI 操作走 `Application.Current.Dispatcher`。
8. **资源清理**：`Unload()` 里释放 HttpClient/定时器/事件订阅。HttpClient 长期持有、随插件生命周期复用。

## 构建

```powershell
dotnet build <PluginName>/<PluginName>.csproj -c Release
```

- `CopyPlugin` Target 自动复制主 DLL 到 `<PluginName>/plugin/`。
- DiaryPlugin 及之后的新插件带 `UpdateSHA` Target：构建后自动调 `UpdateSHA_Helper` 更新 `PluginList.json` 里的 SHA256。
- 老插件没有该 Target，用 `Update-PluginSHA.ps1 -PluginId <ID> -DllPath <DLL>` 手动更新。

## 上架到插件商店

商店清单就是根目录 `PluginList.json`，一个插件一条（`Name`/`Author`/`Description` 四语言/`File` 下载 URL/`SHA256`/可选 `Published`）。细节见 README「上架到插件商店」一节。要点：

- `SHA256` 由脚本/构建写，别手填。
- 半成品写 `"Published": false` 占位（商店完全不出现、也不给已装用户推更新），做完改 `true`。
- 值必须是不带引号的 `true`/`false`，写成 `"false"` 字符串也能认但日志会提醒；写 `0`/`"yes"` 按已上线处理。

## 已知坑（踩过的，别再踩）

- **宿主内没有供插件用的 Console**；日志必须走 Logger。
- **HttpHandlerPool 的 HttpClient 不能 Dispose**（长期持有的客户端会在 12 分钟后 ObjectDisposedException）——插件自建的 HttpClient 随插件生命周期持有即可，别频繁建销。
- **标记模式 vs 原生工具的执行时机**：依赖回复渲染会话的插件（要贴 UI 的）必须设 `ToolSchema.RequiresReplySession = true`，否则在工具循环里拿不到 sessionId（详见 [tool-schema.md](docs/interfaces/tool-schema.md#requiresreplysession不导出为原生工具)）。
- **Summarize 不要把错误文案当返回值**：失败抛异常、成功可返回空串，返回值无法与真总结区分（宿主曾因此丢掉 2151 条消息）。
- **XAML**：根元素不挂事件；自定义控件命名会被宿主截胡。
- **无网络测试**：本地验证别真的打 LLM API；192.0.2.1 是文档保留地址可用于占位 URL。

## 实机验证清单

交付前逐项确认：

- [ ] 插件出现在设置 → 插件列表，能启用/禁用/卸载
- [ ] AI 能按 Examples/ToolSchema 正确生成调用标记并执行（至少验证一次真实调用）
- [ ] `action(setting)` 能打开设置窗口（或 IPluginTab 面板在设置窗口正常显示）
- [ ] 配置保存后重启宿主仍生效（PluginConfigHelper 落库）
- [ ] 禁用插件后 AI 不再调用它；重新启用恢复正常
- [ ] 多语言描述至少覆盖 zh-hans 和 en
- [ ] PluginList.json 条目 SHA256 与发布的 DLL 一致（构建 Target 或脚本写入）
