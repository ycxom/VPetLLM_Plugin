# 界面扩展接口

## IPluginTab：设置窗口内嵌面板

命名空间：`VPetLLM.Core.Abstractions.Interfaces.Plugin`。

让带 UI 的插件把自己的界面"释放"到 VPetLLM 设置窗口的「插件面板」Tab 下，以内嵌子 Tab 呈现（而非各自弹独立窗口）。

```csharp
public interface IPluginTab : IVPetLLMPlugin
{
    /// 子 Tab 标题。插件按 Settings.Language 自行返回本地化文本。
    string TabTitle { get; }

    /// 创建面板内容。宿主在 UI 线程调用，并把返回元素挂进 Tab。
    /// 每次调用应返回新实例（设置窗口每次打开都会重建面板）。
    System.Windows.FrameworkElement CreatePanel();
}
```

要点：

- 面板是 WPF `FrameworkElement`（通常 UserControl），返回**共享框架类型**——宿主与插件之间无跨 `AssemblyLoadContext` 的类型耦合。
- `TabTitle` 按语言返回：`public string TabTitle => (_vpetLLM?.Settings.Language == "en") ? "Diary" : "日记";`
- `CreatePanel` 每次返回新实例，不要缓存复用。
- 参考实现：`DiaryPlugin`（星云图查看页）、`AppLauncherPlugin`、`WebSearchPlugin`、`ForegroundAppPlugin`、`OneBotPlugin`、`TerminalPlugin`、`RemoteChatPlugin`、`MinecraftVersionPlugin`。

## 独立设置窗口（旧方式）

不实现 `IPluginTab` 时，可以在 `Function` 里响应 `action(setting)` 弹独立窗口：

```csharp
public Task<string> Function(string arguments)
{
    if (arguments.Trim().ToLower() == "action(setting)")
    {
        Application.Current.Dispatcher.Invoke(() =>
        {
            var settingWindow = new YourSettingWindow();
            settingWindow.Show();
        });
        return Task.FromResult("设置窗口已打开。");
    }
    // ... 其他逻辑
}
```

注意：XAML 里给自定义控件起名会被宿主截胡（`VPetLLM.VPetLLM`），根元素不要挂事件——这是宿主 XAML 编译器的已知约束，插件自己的 XAML 一般不受影响，但跨程序集继承窗口样式时会撞上。

## ILocalizedDescription：未初始化时也能给出本地化描述

命名空间：`VPetLLM.Core.Abstractions.Interfaces.Plugin`。

可选接口：让插件在**未初始化**（`Initialize` 未被调用、`_vpetLLM` 为 null）的情况下也能给出本地化描述。设置窗口只是要显示一行文字，实现了它的插件就不会被主程序临时启停（否则只能靠反射注入宿主引用，见宿主 `PluginDescriptionProbe`）。

```csharp
public interface ILocalizedDescription
{
    string GetLocalizedDescription(VPetLLM host);
}
```

实现时必须是**纯函数**：只读 host 的语言设置，不要连网络、不要起线程、不要写配置。

参考实现：`ForegroundAppPlugin`。
