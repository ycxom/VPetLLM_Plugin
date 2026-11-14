# 运行时介入接口

## IPluginTakeover：接管消息处理

命名空间：`VPetLLM.Core.Abstractions.Interfaces.Plugin`。

允许插件完全接管消息处理流程（如流式处理）：

```csharp
public interface IPluginTakeover : IVPetLLMPlugin
{
    bool SupportsTakeover { get; }

    Task<bool> BeginTakeoverAsync(string initialContent);

    /// 处理接管期间的内容片段，返回是否继续接管
    Task<bool> ProcessTakeoverContentAsync(string content);

    Task<string> EndTakeoverAsync();

    /// 检查当前累积的内容是否应该结束接管
    bool ShouldEndTakeover(string content);
}
```

## IProcessingLifecyclePlugin：处理生命周期介入

命名空间：`VPetLLM.Core.Abstractions.Interfaces.Plugin`。

在 VPetLLM 处理消息的不同阶段介入：

```csharp
public interface IProcessingLifecyclePlugin : IVPetLLMPlugin
{
    /// 用户输入已接收、尚未发给 LLM 时调用。返回的 context 会传给后续阶段。
    Task<object?> OnProcessingStartAsync(string userInput);

    /// LLM 开始返回响应时调用（流式或非流式）
    Task OnResponseStartAsync(object? context);

    /// 处理全部完成（包括插件调用）后调用
    Task OnProcessingCompleteAsync(object? context);

    /// 处理过程发生错误时调用
    Task OnProcessingErrorAsync(object? context, Exception exception);
}
```

## IDynamicInfoPlugin：动态信息注入

命名空间：`VPetLLM.Core.Abstractions.Interfaces.Plugin`。

向系统提示词注入动态信息（如监控数据），宿主会定期调用：

```csharp
public interface IDynamicInfoPlugin : IVPetLLMPlugin
{
    /// 返回要加进系统提示词的动态信息；null/空表示本轮没有
    string GetDynamicInfo();
}
```

参考实现：`SystemInfoPlugin`（系统版本）、`ForegroundAppPlugin`（前台应用 + 播放媒体）。

## 主动发送消息

```csharp
// 方法 1：通过 ChatCore 发送（触发一轮完整对话，AI 会开口回复）
await _vpetLLM.ChatCore.Chat("消息内容", true);
// 第二参 isRetry 是重试递归守卫：true 表示本次调用本身就是重试，失败时不再自动重试

// 方法 2：通过 PluginHandler 发送格式化消息
VPetLLM.Handlers.PluginHandler.SendPluginMessage("plugin_name", "消息内容");
```

> 注意：插件的回执和主动调用最终经由 `ChatDispatcher` 统一灌入（串行化 + 200ms 合并窗口）。插件侧直接调 `ChatCore.Chat` 目前仍可用，但宿主内部所有灌入都走调度器——并发灌入会让 AI「回答两遍」，所以耗时操作完成后一次性回灌，别拆成多条。

## 访问宿主能力

```csharp
var settings = _vpetLLM.Settings;               // AiName / UserName / Language ...
var history = _vpetLLM.GetChatHistory();
await _vpetLLM.PlayTTSAsync("要说的话");
var animations = _vpetLLM.GetAvailableAnimations();
```

## 直接调用 LLM：LLMEntry

```csharp
var response = await _vpetLLM.LLMEntry.CallAsync("你的消息");
```

- 一行调用，自动记录日志（调用者、消息、响应、耗时，前缀 `[LLM Call]`）
- 不影响主对话历史
- 支持所有渠道（OpenAI、Ollama、Gemini、Free）
- 外部应用调用时日志显示 `ExternalProgram:` 前缀
- `_vpetLLM.LLMEntry` 可能为 null（宿主未就绪），用前判空

## 对话灌入：ChatDispatcher（进阶）

宿主所有「让 AI 开口」的入口统一过 `VPetLLM.Utils.Common.ChatDispatcher` 闸门：单线工作队列串行化 + 静默窗口（默认 200ms）合并灌入。公开入口：

```csharp
var reply = await ChatDispatcher.SubmitAsync(
    text,
    ChatPriority.Plugin,        // User=0 / Interaction=1 / Plugin=2 / System=3
    source: "MyPlugin",         // 仅日志用
    exclusive: true);           // 需要拿回"只属于自己这条"的回复时传 true（同批合并的调用方共享同一份回复）
```

需要精确拿回自己那条的回复时用 `SubmitAsync(exclusive: true)` 而不是 `ChatCore.Chat`（后者拿不到回执的对应关系）。
