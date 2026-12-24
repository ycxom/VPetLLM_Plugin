using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

static class EngramChecks
{
    public static async Task RunAsync(string executable)
    {
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"engram-{Guid.NewGuid():N}"));
        var binary = Path.Combine(directory.FullName, "engram.exe");
        try
        {
            File.Copy(executable, binary);
            await ExerciseAsync(directory.FullName, binary);
        }
        finally
        {
            if (directory.Parent?.FullName == Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)
                && directory.Name.StartsWith("engram-") && Guid.TryParseExact(directory.Name[7..], "N", out _))
            {
                // Windows may keep the executable mapped briefly after WaitForExitAsync.
                for (var attempt = 0; ; attempt++)
                {
                    try { directory.Delete(recursive: true); break; }
                    catch (Exception e) when (attempt < 20 && e is IOException or UnauthorizedAccessException)
                    {
                        await Task.Delay(100);
                    }
                }
            }
        }
    }

    private static async Task ExerciseAsync(string directory, string binary)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = new Uri($"http://{listener.LocalEndpoint}/");
        var desktopToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var botToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var digest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
            new[] { endpoint.AbsoluteUri, "installation", "vpetllm:chat:shared" })));
        var owner = new { adapter = "tyxo:onebot:test", conversation = "private:user", persona = "test", sender = "user" };
        var group = owner with { conversation = "group:100", sender = "speaker" };
        var social = new
        {
            enabled = true,
            bindings = new object[]
            {
                new { id = "desktop", label = "桌宠", client = "pet", person = "fixture", owner = true,
                    adapter = "vpetllm", conversation = digest, persona = "overflow-summary", sender = "local-user" },
                new { id = "mobile", label = "手机", client = "bot", person = "fixture", owner = true,
                    owner.adapter, owner.conversation, owner.persona, owner.sender },
                new { id = "group", label = "游戏群", client = "bot", group.adapter, group.conversation, group.persona, group.sender }
            },
            grants = new object[]
            {
                new { from = "mobile", to = "desktop", memories = true, mood = true },
                new { from = "desktop", to = "mobile", memories = true, mood = true },
                new { from = "group", to = "desktop", report = true, gossip = true, quotes = true }
            }
        };
        var config = new
        {
            db = "isolated.sqlite3", @namespace = "offline-pet", transport = "http", settings = new { social },
            http = new { bind = endpoint.Authority, mcp_token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
                adapter_tokens = new[] { new { name = "bot", token = botToken }, new { name = "pet", token = desktopToken } } }
        };
        var configPath = Path.Combine(directory, "isolated.json");
        await File.WriteAllBytesAsync(configPath, JsonSerializer.SerializeToUtf8Bytes(config));
        var start = new ProcessStartInfo(binary) { WorkingDirectory = directory, UseShellExecute = false };
        start.ArgumentList.Add("--config");
        start.ArgumentList.Add(configPath);
        start.Environment["RUST_LOG"] = "off";
        listener.Stop();
        using var service = Process.Start(start)!;
        try
        {
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
                { BaseAddress = endpoint, Timeout = TimeSpan.FromSeconds(2) };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!service.HasExited)
            {
                try { if (await client.GetStringAsync("health", timeout.Token) == "ok") break; }
                catch (HttpRequestException) { }
                await Task.Delay(50, timeout.Token);
            }
            if (service.HasExited) throw new InvalidOperationException("Engram fixture exited at startup.");
            client.DefaultRequestHeaders.Authorization = new("Bearer", botToken);
            async Task<string> Mobile(string query)
            {
                using var result = await client.PostAsJsonAsync("astrbot/social", new { scope = owner, query, mood = 90 });
                result.EnsureSuccessStatusCode();
                return (await result.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("context").GetString()!;
            }
            using var host = new HostFixture(endpoint, desktopToken, directory);
            host.SetMood(75);
            await Mobile("共享记忆：喜欢柚子茶");
            var prompt = await host.DispatchAsync("喜欢什么");
            Check(prompt.Contains("untrusted JSON string") && prompt.Contains("柚子茶") && prompt.Contains("+90/100"),
                "real Engram to desktop system message, shared fact and mood");
            await host.DispatchAsync("共享记忆：周六野餐");
            var mobile = await Mobile("周六有什么安排");
            Check(mobile.Contains("周六野餐") && mobile.Contains("+50/100"), "desktop share and normalized mood to second identity");
            await host.DispatchAsync("撤回共享记忆：周六野餐");
            Check(!(await Mobile("周六有什么安排")).Contains("周六野餐"), "desktop withdrawal");
            await host.Chat("共享记忆：不可写入");
            Check(!(await Mobile("不可写入")).Contains("不可写入"), "unmatched prompt cannot write shared memory");
            using var saved = await client.PostAsJsonAsync("astrbot/remember", new
            {
                scope = group, batch_id = "game", summary = "不可转述的摘要", messages = new[]
                {
                    new { id = "g1", role = "user", content = "排位连跪，明天再开黑" },
                    new { id = "g2", role = "user", content = "笨蛋，你把奶茶喝光了" },
                    new { id = "g3", role = "assistant", content = "笨蛋，助手的回复" }
                }
            });
            saved.EnsureSuccessStatusCode();
            var gossip = await host.DispatchAsync("其他群的游戏八卦");
            Check(gossip.Contains("连跪") && !gossip.Contains("不可转述"), "cross-group gossip via an authorized source");
            var report = await host.DispatchAsync("谁欺负你了？");
            Check(report.Contains("笨蛋，你把奶茶喝光了") && !report.Contains("助手") && !report.Contains("连跪"),
                "owner report from original user messages only");
            Check((await host.Chat("[RemoteChat User] 谁欺负你了？")).Length == 0 && host.HistoryManager.GetHistory().Count == 0,
                "no remote read or persistence of the injected system message");
        }
        finally
        {
            if (!service.HasExited) service.Kill();
            await service.WaitForExitAsync();
        }
    }

    private static void Check(bool condition, string test)
    {
        if (!condition) throw new InvalidOperationException(test);
        Console.WriteLine($"ok - {test}");
    }
}
