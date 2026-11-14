# 基础接口：IVPetLLMPlugin

所有插件必须实现的基础接口。命名空间：`VPetLLM.Core.Abstractions.Interfaces.Plugin`。

```csharp
public interface IVPetLLMPlugin
{
    string Name { get; }
    string Author { get; }
    string Description { get; }
    string Parameters { get; }
    string Examples { get; }
    bool Enabled { get; set; }
    string FilePath { get; set; }

    void Initialize(VPetLLM plugin);
    void Unload();
}
```

> 注意：接口本身**没有** `Function` 和 `Log` 成员。可被 AI 调用的插件另实现 `IActionPlugin`（见 [AI 调用](ai-calling.md)）；`Log` 只是示例代码里的私有辅助方法，写 `_vpetLLM?.Log(...)` 或 `VPetLLM.Utils.Logger.Log(...)` 均可。

## 成员说明

| 成员 | 说明 |
| --- | --- |
| `Name` | 插件标识，AI 通过它调用插件。用小写字母和下划线（如 `my_plugin`） |
| `Author` | 作者名 |
| `Description` | 详细描述。**AI 依靠它理解插件功能并生成调用指令**，按 `Settings.Language` 多语言返回（见下） |
| `Parameters` | 参数格式说明（仅走旧式自由文本声明时有用；实现 `IToolSchemaPlugin` 后它不再被拼进 Prompt） |
| `Examples` | 调用示例，格式见 [ai-calling.md](ai-calling.md)（标记之间的那段参数文本） |
| `Enabled` | 是否启用（来自宿主插件列表的勾选状态） |
| `FilePath` | DLL 路径，宿主加载时设置 |
| `Initialize(VPetLLM plugin)` | 加载时调用。保存 `plugin` 引用（即 `_vpetLLM`），在此读配置、启动服务 |
| `Unload()` | 卸载时调用。释放资源（HttpClient、定时器、订阅等） |

## Description 多语言写法

```csharp
public string Description
{
    get
    {
        if (_vpetLLM is null) return "默认描述。";   // 未初始化时的兜底
        switch (_vpetLLM.Settings.Language)
        {
            case "ja": return "日本語の説明";
            case "zh-hans": return "简体中文描述";
            case "zh-hant": return "繁體中文描述";
            case "en":
            default: return "English description";
        }
    }
}
```

## 生命周期要点

- 宿主在**线程池**上构造插件实例，此时早于读存档、建主界面（`Save`/`Graph`/`Main` 全为 null）——碰宿主的初始化一律放 `Initialize`，收尾放 `Unload`。
- 启用状态由宿主插件列表管理；只有启用的插件才会走 `Initialize`。
- 卸载走影子拷贝 + `AssemblyLoadContext` 热卸载，`Unload` 返回前别留正在跑的后台任务引用。

## 相关接口

- 让 AI 能调用：[IActionPlugin](ai-calling.md)
- 结构化调用契约（推荐）：[IToolSchemaPlugin](tool-schema.md)
- 保存配置：[IPluginWithData 与 PluginConfigHelper](config.md)
- 设置窗口内嵌面板：[IPluginTab](ui.md)
