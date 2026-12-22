# Engram 记忆镜像

EngramMemoryPlugin 将 VPetLLM 已保存的长期记忆摘要复制到 Engram。VPetLLM 的聊天记录、摘要和本地记忆功能继续使用原有 SQLite 数据库。Engram 离线时，本地记忆仍然可用。镜像待发送的摘要保存在插件数据目录的 SQLite 队列里，重启后继续补传。

## 安装和配置

1. 更新 VPetLLM 本体。这个版本的插件需要宿主提供 `IMemoryMirrorPlugin`。
2. 下载与你的宿主对应的插件 DLL（[WPF](plugin/EngramMemoryPlugin.dll) 或 [Avalonia](plugin-avalonia/EngramMemoryPlugin.dll)），放入 VPetLLM 的 `Plugin` 目录，加载后启用 `engram_memory`。
3. 在 Engram 管理页的「服务配置 → 基础设置 → 接入令牌」创建机器人接入令牌。
4. 打开「VPetLLM 设置 → 插件面板 → Engram」，填入服务根地址（例如 `http://127.0.0.1:8765`）和接入令牌，测试连接后保存。地址留空时仅使用 VPetLLM 本地记忆。

连接后，VPetLLM 按本地记忆范围增量补传仍有效的历史摘要，并镜像后续新归档。发送内容为清理后的记忆摘要。在线时，插件也会用当前用户输入查找相同范围的云端记忆。不同安装及本地历史范围默认隔离。更新配置时保留原安装标识，队列按 Engram 地址分别保存。

同步方向为 VPetLLM 到 Engram。云端检索结果用于当前请求，云端编辑或删除与本地编辑或删除分别在各自的数据库处理。只给自己信任的服务配置镜像地址。配置和队列应与其他个人聊天数据一起保管。
