#if VPET_AVALONIA
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using PanelElement = Avalonia.Controls.Control;
#else
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using PanelElement = System.Windows.FrameworkElement;
#endif
using VPetLLM.Infrastructure.Configuration;

namespace EngramMemoryPlugin;

public sealed partial class EngramMemoryPlugin
{
    public PanelElement CreatePanel()
    {
        var text = Text.For(_host?.Settings.Language);
        var fields = new StackPanel { Margin = new Thickness(16), MaxWidth = 640 };
        var url = new TextBox { Text = _settings.ServerUrl, MinHeight = 32 };
#if VPET_AVALONIA
        var token = new TextBox { Text = _settings.AdapterToken, PasswordChar = '●', MinHeight = 32 };
#else
        var token = new PasswordBox { Password = _settings.AdapterToken, MinHeight = 32 };
#endif
        var save = new Button { Content = text.Save, Padding = new Thickness(14, 6, 14, 6), MinHeight = 36 };
        var test = new Button { Content = text.Test, Padding = new Thickness(14, 6, 14, 6), MinHeight = 36 };
        var status = new TextBlock
        {
            Text = _settings.ServerUrl.Length == 0 ? text.LocalOnly : text.Saved,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0)
        };
        AutomationProperties.SetName(url, text.Url);
        AutomationProperties.SetName(token, text.Token);
        fields.Children.Add(new TextBlock { Text = text.Description, TextWrapping = TextWrapping.Wrap });
        fields.Children.Add(new TextBlock { Text = text.Url, Margin = new Thickness(0, 16, 0, 4) });
        fields.Children.Add(url);
        fields.Children.Add(new TextBlock { Text = text.Token, Margin = new Thickness(0, 12, 0, 4) });
        fields.Children.Add(token);
        fields.Children.Add(new TextBlock { Text = text.Help, Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap });
        var actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        save.Margin = new Thickness(0, 0, 8, 0);
        actions.Children.Add(save);
        actions.Children.Add(test);
        fields.Children.Add(actions);
        fields.Children.Add(status);
        var conversation = new TextBox
        {
            Text = ConversationId(), IsReadOnly = true, MinHeight = 32, TextWrapping = TextWrapping.Wrap
        };
        AutomationProperties.SetName(conversation, text.Conversation);
        fields.Children.Add(new TextBlock { Text = text.Conversation, Margin = new Thickness(0, 16, 0, 4), TextWrapping = TextWrapping.Wrap });
        fields.Children.Add(conversation);
        fields.Children.Add(new TextBlock { Text = text.SocialHelp, Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap });

        string ConversationId()
        {
            // Match the host's MemoryMirror.Scope even before its first summary exists.
            var provider = _host?.Settings?.SeparateChatByProvider == true ? _host.ChatCore?.Name : "";
            if (provider is null)
                return "";
            var scope = provider.Length == 0 ? "vpetllm:chat:shared" : $"vpetllm:chat:provider:{provider}";
            return Volatile.Read(ref _mirror)?.ConversationId(scope) ?? "";
        }

        string ReadToken()
        {
#if VPET_AVALONIA
            return token.Text?.Trim() ?? "";
#else
            return token.Password.Trim();
#endif
        }

        save.Click += (_, _) =>
        {
            var credential = ReadToken();
            if (!TryGetEndpoint(url.Text?.Trim() ?? "", credential, out var address))
            {
                status.Text = text.Invalid;
                return;
            }

            var mirror = Volatile.Read(ref _mirror);
            if (mirror is null)
            {
                status.Text = text.Unavailable;
                return;
            }

            var updated = new Settings
            {
                ServerUrl = address?.AbsoluteUri ?? "",
                AdapterToken = address is null ? "" : credential,
                InstallationId = _settings.InstallationId
            };
            if (!PluginConfigHelper.Save(ConfigurationName, updated))
            {
                status.Text = text.SaveFailed;
                return;
            }

            _settings = updated;
            mirror.Configure(address, updated.AdapterToken, updated.InstallationId);
            url.Text = updated.ServerUrl;
            conversation.Text = ConversationId();
#if VPET_AVALONIA
            token.Text = updated.AdapterToken;
#else
            token.Password = updated.AdapterToken;
#endif
            status.Text = address is null ? text.LocalOnly : text.Saved;
        };

        test.Click += async (_, _) =>
        {
            var credential = ReadToken();
            if (!TryGetEndpoint(url.Text?.Trim() ?? "", credential, out var address) || address is null)
            {
                status.Text = text.Invalid;
                return;
            }

            var mirror = Volatile.Read(ref _mirror);
            if (mirror is null)
            {
                status.Text = text.Unavailable;
                return;
            }

            url.IsEnabled = token.IsEnabled = test.IsEnabled = save.IsEnabled = false;
            status.Text = text.Testing;
            try
            {
                status.Text = await mirror.TestConnectionAsync(address, credential, CancellationToken.None)
                    ? text.Connected : text.ConnectionFailed;
            }
            catch (OperationCanceledException)
            {
                status.Text = text.ConnectionFailed;
            }
            finally
            {
                url.IsEnabled = token.IsEnabled = test.IsEnabled = save.IsEnabled = true;
            }
        };

        return new ScrollViewer { Content = fields, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    }

    private sealed record Text(string Description, string Url, string Token, string Help, string Save,
        string Test, string LocalOnly, string Saved, string Invalid, string Unavailable, string SaveFailed,
        string Testing, string Connected, string ConnectionFailed, string Conversation, string SocialHelp)
    {
        public static Text For(string? language) => language switch
        {
            "zh-hans" => new(
                "保留 VPetLLM 本地记忆，并将长期摘要复制到 Engram。云端离线时仍可使用本地记忆。",
                "Engram 服务地址", "适配器令牌", "使用 Engram 服务根地址和机器人接入令牌。留空服务地址时只使用本地记忆。",
                "保存", "测试连接", "当前仅使用本地记忆。", "镜像设置已保存。",
                "请输入有效的 HTTP(S) 服务地址和适配器令牌。", "请先启用 Engram 插件。", "保存失败，请重试。",
                "正在测试连接…", "Engram 连接可用。", "连接失败，请检查服务地址、令牌和 Engram 接入设置。",
                "社交绑定的会话标识（只读）", "保存后，将此标识复制到 Engram 的社交绑定。社交查询会发送本地输入和可用的桌宠心情。共用聊天历史的其他入口可能看到回复。"),
            "zh-hant" => new(
                "保留 VPetLLM 本機記憶，並將長期摘要複製到 Engram。雲端離線時仍可使用本機記憶。",
                "Engram 服務位址", "介接權杖", "請使用 Engram 服務根位址和機器人介接權杖。留空服務位址時只使用本機記憶。",
                "儲存", "測試連線", "目前僅使用本機記憶。", "鏡像設定已儲存。",
                "請輸入有效的 HTTP(S) 服務位址和介接權杖。", "請先啟用 Engram 外掛程式。", "儲存失敗，請重試。",
                "正在測試連線…", "Engram 連線可用。", "連線失敗，請檢查服務位址、權杖及 Engram 介接設定。",
                "社交綁定的對話識別碼（唯讀）", "儲存後，將此識別碼複製到 Engram 的社交綁定。社交查詢會傳送本機輸入及可用的桌寵心情。共用聊天記錄的其他入口可能看到回覆。"),
            "ja" => new(
                "VPetLLM の記憶をローカルに保持し、長期記憶の要約を Engram にコピーします。オフラインでもローカルの記憶を使えます。",
                "Engram サーバーの URL", "アダプタートークン", "Engram のベース URL とボット連携用トークンを入力してください。URL が空の場合はローカルの記憶だけを使います。",
                "保存", "接続をテスト", "ローカルの記憶のみを使用中です。", "ミラー設定を保存しました。",
                "有効な HTTP(S) URL とアダプタートークンを入力してください。", "先に Engram プラグインを有効にしてください。", "保存できませんでした。もう一度お試しください。",
                "接続を確認中…", "Engram に接続できました。", "接続できませんでした。URL、トークン、Engram の連携設定を確認してください。",
                "ソーシャル連携用の会話 ID（読み取り専用）", "保存後、この ID を Engram のソーシャル設定にコピーします。照会時にローカル入力と取得できたペットの気分を送信します。履歴を共有する他のチャットからも返信が見える場合があります。"),
            _ => new(
                "Keep VPetLLM memory locally and copy long-term summaries to Engram. Local memory is available when Engram is offline.",
                "Engram server URL", "Adapter token", "Enter the Engram base URL and a bot adapter token. Leave the URL empty to use local memory only.",
                "Save", "Test connection", "Using local memory only.", "Mirror settings saved.",
                "Enter a valid HTTP(S) server URL and adapter token.", "Enable the Engram plugin first.", "Could not save settings. Try again.",
                "Testing connection…", "Engram connection verified.", "Could not connect. Check the URL, token, and Engram adapter settings.",
                "Conversation ID for social sharing (read-only)", "After saving, copy this ID into the Engram social binding. Social queries send local input and the pet’s mood when available. Other chats using the same history may see replies.")
        };
    }
}
