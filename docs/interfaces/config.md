# 配置管理：IPluginWithData 与 PluginConfigHelper

## 推荐方式：PluginConfigHelper（SQLite）

**从 v2.0 开始，所有插件配置统一存储在 SQLite 数据库**，命名空间 `VPetLLM.Infrastructure.Configuration`：

```csharp
using VPetLLM.Infrastructure.Configuration;

public class MyPlugin : IVPetLLMPlugin, IPluginWithData
{
    private MySettings _settings = new();
    public string PluginDataDir { get; set; } = ""; // 保留以兼容接口，但不再使用

    public void Initialize(VPetLLM.VPetLLM plugin)
    {
        _vpetLLM = plugin;
        _settings = PluginConfigHelper.Load<MySettings>("MyPlugin");   // 一行加载
    }

    public void Unload()
    {
        PluginConfigHelper.Save("MyPlugin", _settings);                // 一行保存
    }

    public class MySettings
    {
        public string ApiKey { get; set; } = "";
        public int Timeout { get; set; } = 30;
        public bool Enabled { get; set; } = true;
    }
}
```

### API

| 方法 | 说明 | 返回值 |
| --- | --- | --- |
| `Load<T>(pluginName)` | 从数据库加载配置 | 配置对象（不存在则返回 `new T()`） |
| `Save<T>(pluginName, config)` | 保存配置到数据库 | `bool` |
| `ExistsInDatabase(pluginName)` | 检查配置是否存在 | `bool` |
| `GetDatabasePath()` | 获取数据库路径 | `string` |

### 存储位置

- 数据库：`%USERPROFILE%\Documents\VPetLLM\settings.db`
- 表：`plugin_data`，类型 `"Plugin"`

### 优势

- 极简 API（1 行读写）；统一管理备份；启动时自动从旧 JSON 迁移（读 JSON → 入库 → 删文件）；多 VPet 实例共享配置；内置异常处理与日志。

### 配置名约定

与插件目录名一致（如目录 `Pixiv` → 配置名 `"Pixiv"`）。

## IPluginWithData

```csharp
public interface IPluginWithData
{
    // 插件数据目录路径，由 VPetLLM 自动设置
    // 注意：从 v2.11.40 开始，推荐用 PluginConfigHelper 管理配置，此属性保留兼容
    string PluginDataDir { get; set; }
}
```

## 旧方式（已过时，不推荐）

```csharp
// ❌ 手动读写 JSON 文件
var path = Path.Combine(PluginDataDir, "MyPlugin.json");
var json = JsonConvert.SerializeObject(_settings, Formatting.Indented);
File.WriteAllText(path, json);
```

不推荐原因：代码冗长、要手动处理异常和文件存在性、多实例配置不同步、难以统一管理备份。

## 依赖设置

`PluginConfigHelper` 在宿主 `VPetLLM.dll` 里，插件引用宿主 DLL 时设 `Private=false`（运行时用宿主已加载的程序集）；若用 `Microsoft.Data.Sqlite`，同样引用宿主 plugin 目录里已随宿主发布的 DLL、`Private=false`——插件发布受**单 DLL 限制**，不能携带自己的依赖。详见[项目配置](../README.md#项目配置-csproj)。
