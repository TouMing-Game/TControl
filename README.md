# TControl

Unity 编辑器中的虚拟键盘、手柄和多指触控工具。可以编辑按键布局、录制和回放触控片段。

![TControl Unity 编辑器窗口](Documentation~/TControl.png)

## 安装

需要 Unity 6.3 或更高版本，以及已加入 PATH 的 Git。打开 `Window → Package Management → Package Manager`，从 `+` 菜单选择 **Install package from git URL**。 输入以下地址。

```text
https://github.com/TouMing-Game/TControl.git#v0.1.0
```

如果项目已有同一插件的 Assets 副本，迁移前请先备份，再移除旧副本，避免重复的程序集和资源 GUID。

## 使用

在 Player Settings 中将 Active Input Handling 设为 **Input System Package (New)** 或 **Both**。

通过 `Window → TControl` 打开窗口。键盘和手柄可以在编辑模式预览，进入播放模式后可向游戏发送输入。触屏页可在窗口内编辑多指轨迹，支持导入和导出 JSON 片段。

开发版的手柄页支持 **P1～P4**。例如在 P1 勾选「锁定轴与按键」并向右拖动左摇杆，切换到 P2 即可在 P1 持续移动时操作 P2。「释放当前手柄」只复位选中的手柄，「全部释放」结束整个会话。播放模式中通过 Input System 按需创建独立的 `TControlP1`～`TControlP4` 设备。游戏需要按设备读取输入，或通过 `PlayerInput` 配对玩家。

Android 真机录制需要 ADB 和允许访问的触控设备。通过 [TQA](https://github.com/TouMing-Game/TQA) 可从 HTTP 或 MCP 调用 TControl。

本仓库 0.2.0 开发版为 TQA 任务提供首批输入边界和累计回读。TQA 0.2.0 与 TControl 0.2.0 配套，以上 Git 标签安装命令对应已发布的 0.1.0。
