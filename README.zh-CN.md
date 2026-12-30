# Skyreach

[English](README.md) · 简体中文

Skyreach 把 **Codex、Claude Code 和 Antigravity** 放进 Windows 悬浮窗。玩游戏时，你可以直接提问、听回答，也可以把工作交给项目里的对话，随时查看进度，不用切换窗口。

![Skyreach 简体中文完整窗口，显示 DeepSeek Whale 桌宠、谜题设计对话、运行中的任务和消息草稿](docs/screenshots/skyreach-zh.png)

*图中以虚构的解谜游戏为例。一个任务正在进行，一个已经完成，输入框里还有一条尚未发送的消息。*

## 开始第一次对话

1. **安装 Skyreach。** 从 [GitHub 发布页](https://github.com/ok-oldking/Skyreach/releases)下载安装程序，或解压完整 ZIP 包，运行 `Skyreach.exe`。也可以使用 .NET 10 SDK [从源码构建](docs/development.md#building)。
2. **在这台电脑上登录一个智能体。** 设置向导会检查本机有哪些可用的智能体，选一个就能开始。

   | 智能体 | 需要安装并登录的软件 |
   | --- | --- |
   | [Codex](docs/user-guide.md#connect) | Codex 桌面版或 Codex CLI（`codex login`） |
   | [Claude Code](docs/user-guide.md#use-claude-code) | Claude Code CLI（`claude auth login`） |
   | [Antigravity](docs/user-guide.md#use-antigravity) | Antigravity CLI（`agy login`） |

3. **确认权限。** 选择是否开启自动截图和自由麦克风。你可以选择朗读回复的声音，也可以关闭朗读。以后可从**设置 → 常规 → 重新运行设置向导**修改这些选项。
4. **试着提问。** 在输入框里打字，或在向导的麦克风设置页面直接说话。收到回复后，点击左上角的按钮即可切换智能体。

## 语音对话与分享画面

| 想做什么 | 如何操作 |
| --- | --- |
| 发送一条语音消息 | 关闭自由麦克风后，按住**右 Alt** 说话，松开发送。 |
| 免按键对话 | 单独轻按**右 Ctrl** 切换自由麦克风，说完后停顿一下。 |
| 分享指定图片 | 将图片粘贴到输入框，和问题一起发送。 |
| 移动或重新打开窗口 | 拖动桌宠即可移动窗口。点击托盘图标可重新显示完整窗口。 |

以上是默认按键，可在**设置 → 快捷键**中修改。如果游戏在独占全屏模式下挡住悬浮窗，可以切换到无边框模式。

**Codex 能看到什么？** 开启自动截图后，Skyreach 会在你说话时截取当前窗口和各个屏幕的画面，近期截图保存在内存中，供 Codex 按需调取。单纯打字不会触发截图。点击相机按钮关闭自动截图后，已保存的截图会被清空，正在截取的画面也会被丢弃。[了解截图机制](docs/user-guide.md#automatic-screenshots)

## 跟进其他对话里的任务

试着说：“在解谜游戏项目里做一个只用一面镜子的教学关卡。做好后，测试全部三个关卡。” Skyreach 可以把工作交给其他对话，也能让一个任务等另一个任务完成后再开始。点击任务可查看详情。需要你参与时，悬浮窗会提示下一步要做什么。

同一项目的开发任务默认按顺序执行，不同项目可以同时进行。拖动待处理卡片左侧的手柄，或说“把登录修复排到设置页改版前面”，都能调整顺序。当前任务会继续执行，前置任务仍需先完成。相关需求合到一张卡片时，打开详情可以查看各自的验收条件和验证记录。

项目因失败暂停时，可以要求继续修复。点击**恢复队列**只会放行独立任务，不会重发失败任务或将其标为通过。

你还可以[设置周期任务](docs/user-guide.md#scheduled-tasks)，例如每天早上汇总昨天的提交。仅凭一条任务报告，智能体无法停止其他任务或修改项目摘要。

## 连接手机

手机访问默认关闭。电脑端支持配合独立的手机客户端使用。在**设置 → 手机**中开启访问，选择**配对手机**。核对两边屏幕上的字符，确认一致后再点击**允许**。已配对的手机可以请求智能体在这台电脑上执行任务，请只配对自己的设备。

目前没有使用真实手机完成端到端测试的记录。详见[配对步骤与网络要求](docs/user-guide.md#use-skyreach-from-your-phone)。

## 指南与源码

- [用户指南](docs/user-guide.md)介绍语音模型、观察窗口、电脑控制、任务、指令与记忆。
- [开发指南](docs/development.md)介绍构建、测试、打包、更新、架构和现有限制。
- [智能体接入指南](docs/chat-providers.md)介绍如何添加新的智能体。

## 许可证与美术素材

代码采用 [AGPL-3.0](LICENSE) 许可证。内置默认桌宠为 [Skyreach](docs/pet-prototype/skyreach-navigator/)。原 DeepSeek Whale 素材仍保留在仓库中，应用打包时已排除。**DeepSeek Whale 的再分发授权尚未核实。** 分发源码前，请阅读[美术素材声明](assets/pets/deepseek-whale/NOTICE.md)。
