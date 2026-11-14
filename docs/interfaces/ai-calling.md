# AI 调用接口：IActionPlugin

命名空间：`VPetLLM.Core.Abstractions.Interfaces.Plugin`。继承 `IVPetLLMPlugin`，让 AI 能在回复里主动调用你的插件。

```csharp
public interface IActionPlugin : IVPetLLMPlugin
{
    Task<string> Function(string arguments);
}
```

## 调用机制

AI 通过标记格式调用插件：

```
<|plugin_插件名称_begin|> 参数内容 <|plugin_插件名称_end|>
```

旧格式 `[:plugin]pluginName(arguments)` 已弃用。

处理链：AI 生成回复 → `CommandFormatParser` 正则解析标记 → `ActionProcessor` 识别 `plugin_xxx` → `PluginHandler` 找到插件实例调用 `Function(arguments)` → 返回值格式化为 `[Plugin Result: pluginName] ...` → `ResultAggregator` 聚合（2 秒窗口）后回灌给 AI。

## Function 实现要点

- `arguments` 是 AI 按 `Parameters`/`Examples`（或 `IToolSchemaPlugin` 契约）生成的字符串，需要自己解析：

```csharp
public async Task<string> Function(string arguments)
{
    var timeMatch = new Regex(@"time\((\d+)\)").Match(arguments);
    if (!timeMatch.Success)
        return "创建提醒失败：缺少 'time' 参数。";
    // ... 业务逻辑
    return "好的，10 分钟后提醒你。";
}
```

- **设置窗口约定**：`action(setting)` 参数表示打开设置窗口（用户点设置按钮时宿主也会传这个）：

```csharp
if (arguments.Trim().ToLower() == "action(setting)")
{
    Application.Current.Dispatcher.Invoke(() =>
    {
        var window = new YourSettingWindow();
        window.Show();
    });
    return "设置窗口已打开。";
}
```

- 返回友好的错误信息而不是抛异常（异常会被记日志，AI 拿不到原因）。
- 需要桌宠说话/回灌对话时用 `_vpetLLM.ChatCore.Chat(response, true)`（见 [主动发消息](runtime.md#主动发送消息)）。

## 限流

- 默认 5 次/2 分钟（跨消息）；同一消息内的多次调用不受限。

## 注册机制

宿主启动时扫描 `我的文档/VPetLLM/Plugin` 下所有 DLL → 影子拷贝 → `AssemblyLoadContext` 加载 → 实例化实现 `IVPetLLMPlugin` 的类型 → 启用的插件走 `Initialize` → 注册到 ChatCore 并把信息注入系统提示词。

注入格式：

```
Available Plugins:
plugin_name: 描述 Example: `<|plugin_xxx_begin|> ... <|plugin_xxx_end|>`
```

所以 `Description` 和 `Examples` 的质量直接决定 AI 会不会正确调用你。
