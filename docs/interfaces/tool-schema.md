# 结构化调用契约：IToolSchemaPlugin

命名空间：`VPetLLM.Core.Abstractions.Interfaces.Plugin`（模型在 `VPetLLM.Core.Abstractions.Models`）。

可选接口：用结构化方式声明调用契约，取代 `Parameters` 自由文本。宿主把它渲染成 **TypeScript 风格函数签名**写进系统提示词——模型对函数签名的解析准确率远高于散文。未实现本接口的插件行为完全不变（纯增量）。

```csharp
public interface IToolSchemaPlugin : IVPetLLMPlugin
{
    /// 返回 null 表示放弃结构化声明、回退到 Parameters + Examples 老路。
    ToolSchema? GetToolSchema();
}
```

实现应当是**纯函数**：可以读 host 的语言设置本地化文案，但不要连网络、不要起线程。

## 模型结构

```csharp
public sealed class ToolSchema
{
    public string Summary { get; init; } = "";                  // 一句话说明，留空回退插件 Description
    public IReadOnlyList<ToolCallForm> Forms { get; init; }     // 调用形态（可多个）
    public string? Remarks { get; init; }                       // 渲染在所有签名之后的补充说明
    public bool RequiresReplySession { get; init; }             // 见下文「回复渲染会话」
}

public sealed class ToolCallForm
{
    public string Summary { get; init; } = "";                  // 这种形态做什么
    public ToolCallStyle Style { get; init; }                   // 参数风格
    public IReadOnlyList<ToolParameter> Parameters { get; init; }
    public string? Example { get; init; }                       // 标记之间的那段文本；留空自动生成
}

public enum ToolCallStyle
{
    NamedArguments,   // name(value), other(value) —— 绝大多数插件用这种
    RawText           // 整段标记内容就是唯一参数值（Terminal 的命令、MarkdownViewer 的正文）
}

public sealed class ToolParameter
{
    public string Name { get; init; } = "";
    public bool Required { get; init; } = true;
    public string Description { get; init; } = "";
    public IReadOnlyList<string>? EnumValues { get; init; }     // 可选：限定取值
    public string? Default { get; init; }
}
```

## 完整示例

```csharp
using VPetLLM.Core.Abstractions.Interfaces.Plugin;
using VPetLLM.Core.Abstractions.Models;

public ToolSchema? GetToolSchema() => _vpetLLM?.Settings.Language switch
{
    "en" => EnglishSchema(),
    _ => ChineseSchema()
};

private static ToolSchema ChineseSchema() => new()
{
    Summary = "让 AI 等待用户回复一段时间",
    Forms = [new ToolCallForm
    {
        Summary = "等待指定秒数",
        Style = ToolCallStyle.NamedArguments,
        Parameters = [
            new ToolParameter { Name = "seconds", Required = true, Description = "等待时长（秒）" },
            new ToolParameter { Name = "reason", Required = false, Description = "等待原因，会展示给用户" }
        ]
    }],
    Remarks = "等待期间不要重复发送本指令。"
};
```

## RequiresReplySession：不导出为原生工具

设 `true` 表示插件执行依赖「回复渲染会话」（气泡/TTS 独占会话），**不导出为原生工具**、只走标记模式。

原因：标记模式在模型回复**之后**执行，独占会话已建好；原生工具在 LLM 请求**过程中**执行，会话还不存在。Sticker 这类要往界面贴东西的插件在工具循环里拿不到 sessionId，只能空手返回——模型会判断失败并原样重试，白跑几轮还把重复调用写进上下文。这类插件的返回值对模型本没有信息量（模型要的是副作用，不是文本），放进工具表有害无益。

参考实现：`WeatherPlugin`（NamedArguments）、`TerminalPlugin`（RawText）、`StickerPlugin`（RequiresReplySession）。
