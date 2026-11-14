# 渠道用途接口：IChannelModeProvider

命名空间：`VPetLLM.Core.Abstractions.Interfaces.Plugin`。

如果你的插件会通过 `IChatCore.Summarize` 请求独立的 LLM 渠道（如 DiaryPlugin 的日记总结），可以实现此接口向宿主注册自定义「渠道用途」。用户就能在渠道管理里把特定渠道限定为只给你的用途用。

```csharp
using VPetLLM.Core.Abstractions.Interfaces.Plugin;

public class MyPlugin : IVPetLLMPlugin, IChannelModeProvider
{
    // ... IVPetLLMPlugin 其余成员按常规实现 ...

    public IReadOnlyList<ChannelModeDefinition> GetCustomModes() => new[]
    {
        new ChannelModeDefinition
        {
            ModeId = "Diary",          // 用途标识，须与调用 Summarize 时传的 purpose 字符串一致
            DisplayName = "日记",       // 显示名称，按 _vpetLLM.Settings.Language 自行本地化
            Description = "写日记用的渠道"
        }
    };
}
```

配合的调用（DiaryPlugin 实例）：

```csharp
var content = await _vpetLLM.ChatCore.Summarize(systemPrompt, userContent, "Diary");
```

## 规则与行为

- `ModeId` 是路由标识，必须与调用 `IChatCore.Summarize(text, callback, purpose)` 第三参一致；内置的 `Chat`、`Compression`、`Memory`（以及别名 `Overflow`）不可占用。
- 只有**已启用**的插件才会注册用途；插件停用或卸载后，其用途自动从渠道管理界面消失。
- 宿主在打开渠道设置时调用 `GetCustomModes()`（仅对已启用插件）；抛异常不会影响其它插件注册。
- 渠道编辑器里用户可按用途多选限定渠道生效范围；勾「无限制」表示所有用途都用。已保存的旧用途键在你停用后仍会保留（置灰显示，不会被静默丢弃）。
- MOD 启动、更新、启停后，已打开的渠道管理界面会自动刷新用途列表。
- `Summarize` 失败时抛 `SummarizeFailedException`，异常消息是可直接展示的文案；成功时允许返回空串。**不要把错误文案当返回值**——调用方无法与真总结区分（宿主曾因此把一行报错当成总结提交并永久丢掉原文）。

参考实现：`DiaryPlugin`。
