# 从一张参考图制作完整的 Skyreach 桌宠

第一次制作建议选 **v2**。先做一张能当设置缩略图的站姿，再画齐 9 个基础动作共 57 帧和 16 个注视方向，最后打包成一个文件夹，里面只需 `pet.json` 和一张透明静态图集。想先跑通导入，可直接用仓库的 [Piplet 样例](pet-prototype/piplet/)。

## 先确定对照的是哪种格式

- **Skyreach 实现**以本仓库代码为准。[PetSprite.cs 第 12 行](../src/Skyreach.App/Controls/PetSprite.cs#L12)、[PetCatalog.cs 第 5 行](../src/Skyreach.Core/Pets/PetCatalog.cs#L5) 和设置页都称它为 **Codex 格式**。[加载器第 61–69 行](../src/Skyreach.Core/Pets/PetCatalog.cs#L61-L69)定义本地清单的实际读法。
- **“GPT 宠物格式”**在本文特指本机可核验的 OpenAI **ChatGPT Work 模式**插件 `work-pets` **0.1.10**。按包内 `.codex-plugin/plugin.json` 核对作者、用途和版本。下文的「规格」指该包 `skills/create-pet/references/sprite-sheet-contract.md` 的 Supported sprite-sheet layouts，「动作表」指同目录 `animation-rows.md` 的 V2 Animation Rows 和 Row Purposes。安装该版本后可在插件缓存的 `openai-curated-remote/work-pets/0.1.10/` 下复查。
- 两边的基础行、时长和 v2 方向布局吻合。没有独立核实所有 Codex 客户端的事件规则，也无法据此断定其他 GPT 产品共用本地清单。插件规定新建或替换用 v2，允许检查旧 v1，透明 PNG 或 WebP 最大 20 MiB。Skyreach 仍可本地加载 v1。本文只验证本地制作和读取，未验证在线上传或服务端验收。

### 同一只宠物怎样用于 ChatGPT

**先做一只独立完整的 Work Pets v2 宠物，再按需为 Skyreach 补图。** 标准图集的行义、帧数、尺寸和空格保持原样。标准包的 `pet.json` 指向 1× 标准图。Skyreach 可另存一份本地包，换用 3× 图集，无需新增清单字段。移除全部 Skyreach 扩展后，标准部分应能单独交付。

在提供 Work Pets 0.1.10 创建或更新功能的环境中，只把最终标准 v2 PNG/WebP 交给插件流程。按同目录 `upload-session.md` 和图集规格，先完成插件质量检查、动作预览及 `validate_pet_spritesheet` 验证，再由 `prepare_pet_upload` 上传同一文件，用返回的一次性会话创建或更新宠物。无需提交本地 `pet.json`、整个目录或扩展图。本文的拼图脚本只供本地使用，未验证 ChatGPT 能直接导入本地包、接受这些样例或在所有客户端提供该流程。

## 双向查表与分镜

从左往右查某个 Skyreach 状态该画什么，从右往左查参考动作能否在悬浮窗看到。行、列从 0 开始。时长来自 [PetAnimations.All](../src/Skyreach.Core/Pets/PetCatalog.cs#L22-L36)，与插件动作表逐行对照。两版前九行相同，`120×7 + 220` 表示前七帧各 120 毫秒，末帧 220 毫秒。匹配程度指动作含义，参考端的具体触发时机未知。

| Skyreach 触发 → 实际动作 | 行 / 有效列 | 每帧毫秒 | 参考动作及含义 | 对照与画法 |
|---|---|---|---|---|
| 其余状态 → `idle` | 0 / 0–5 | 280, 110, 110, 140, 140, 320 | idle 静息 | 一致。站稳、吸气、闭眼、睁眼、呼气、回稳 |
| 从宠物向右拖 → `running-right` | 1 / 0–7 | 120×7 + 220 | running-right 向屏幕右移动 | 一致。右向接地、压低、经过、腾起，换脚重复 |
| 从宠物向左拖 → `running-left` | 2 / 0–7 | 120×7 + 220 | running-left 向屏幕左移动 | 一致。左向同节奏，核对配饰左右 |
| 悬浮窗无触发 → 已定义 `waving` | 3 / 0–3 | 140×3 + 280 | waving 问候 | 未使用，缺问候事件。抬手、外摆、内摆、放下 |
| 悬浮窗无触发 → 已定义 `jumping` | 4 / 0–4 | 140×4 + 280 | jumping 跳跃 | 未使用，缺跳跃事件。蹲、起、顶点、落地、站稳 |
| 错误 → `failed` | 5 / 0–7 | 140×7 + 240 | failed 失败 | 一致。愣住、缩身、垂头、轻晃后恢复 |
| 自由麦听到讲话，或听写启动、监听 → `waiting` | 6 / 0–5 | 150×5 + 260 | waiting 请求批准、帮助或输入 | 近似回退。标准图画抬眼征询、期待回应，保留请求含义。悬浮窗无专门的审批触发 |
| 等待回复或听写收尾 → `running` | 7 / 0–5 | 120×5 + 220 | running 工作、处理、思考 | 处理和思考准确对应。画专注思索或操作原有道具。发送和等待也共用该行，无法据此确认正在推理 |
| 朗读 → `review` | 8 / 0–5 | 150×5 + 280 | review 检查已完成的工作 | 近似回退。标准图画前倾、凝视、扫视检查，保留审阅含义。悬浮窗无专门的审阅触发 |
| 空闲时看鼠标 → `_look` | 9、10 / 各 0–7 | 按角度选单帧 | look directions A/B | 两边的 v2 扩展，v1 缺失。没有名为 `gaze` 的普通动画 |
| 无对应取帧 | 0 / 6 | 无 | v2 neutral 正面静止姿势 | 参考新图建议填入，旧图可空。Skyreach 跳过此格，静止取 0 行 0 列 |

基础动作没有整行缺失。即使平时看不到挥手和跳跃，制作完整图集仍应画齐。Skyreach 的听写、自由麦和朗读也没有另外的专用行。在清单里加动作名不会增加事件或改变时长。

## 状态怎样切换

1. [OverlayViewModel.UpdatePet](../src/Skyreach.App/ViewModels/OverlayViewModel.cs#L367-L395) 在状态更新、回复、朗读、听写变化时重算，[自由麦回调](../src/Skyreach.App/ViewModels/OverlayViewModel.FreeMic.cs#L255-L261)也会调用它。取第一个满足的条件，优先级为 **错误** `StatusIsError` → **听音** `FreeMicHearing` 或听写 `Starting/Listening` → **朗读** `IsReading` → **处理** `IsReplyPending` 或听写 `Finishing` → **空闲**。例如回复尚未结束时开始朗读，画面由 running 切到 review。只打开自由麦不会持续触发 waiting。
2. [悬浮窗绑定](../src/Skyreach.App/Views/OverlayWindow.axaml#L711-L714)把 `PetState` 交给 `PetSprite.State`。[拖动逻辑](../src/Skyreach.App/Views/OverlayWindow.axaml.cs#L645-L760)优先于上述全部状态。从宠物按下，横纵位移绝对值的较大者首次达到 `4 × DesktopScaling` 时开始拖动。宠物跟随最近一次水平移动方向，反向时立即转身，无需越过起点。纯竖拖起步默认向右，途中竖移保持朝向。松开或丢失捕获清除覆盖，立即采用最新状态。单击展开窗口，不挥手。
3. [Animate、Tick 和 Render](../src/Skyreach.App/Controls/PetSprite.cs#L110-L198) 遇到未知动作退回 idle。换动作从第 0 帧重新计时，同名动作延续，无排队或过渡插帧。控件可见时约每 33 毫秒按实际经过时间推进，按各帧时长循环，末帧后回首帧。进入 idle 或更改空闲设置会重计静止等待时间。`always` 循环，`never` 固定首帧，`timed` 到设定秒数后固定首帧（设置范围 1–3600 秒）。
4. [鼠标位置来源](../src/Skyreach.App/Views/OverlayWindow.axaml.cs#L121)和 [UpdateLook](../src/Skyreach.App/Controls/PetSprite.cs#L163-L179) 决定最终显示。仅 v2 idle、有可用指针和窗口、最近检测到移动不足 5 秒，且距控件中心 **大于 0、小于所在屏幕高度的一半** 时，方向帧覆盖 idle（取不到高度按 1080 像素）。先处理静止设置再选方向，所以 `never` 也能看鼠标。移远、停满 5 秒或回中心后显示底层当前 idle 帧，未暂停的循环仍在推进。

## 设计评估：说话、思考和聆听

**现在可直接使用标准宠物。** Work Pets 0.1.10 规格第 6–8 行明确把思考列入 `running`，把征询和审阅分别留给 `waiting` 和 `review`。Skyreach 缺少准确标准对应的是**听用户说话**和**出声朗读**。不要把第 6 行改成收音姿势，或把第 8 行改成说话口型。

**提案，尚未实现**：只为这两个语义缺口提供可独立选装的动作。三种布局都需要改代码。

| 方案 | 收益与兼容性 |
|---|---|
| 借用基础图格 | 省文件，但没有可跨读者自由分配的格。第 3、4 行只缺悬浮窗触发，挪用会让参考读者在问候或跳跃时播错动作。可日后按原意触发。跳过的 15 格中，v2 有一格留给 neutral，其余须透明，v1 全须透明。实测 `rem--l1` 部分尾格已有像素，不能靠非空判断扩展。v2 第 9、10 行全部用于注视。 |
| 主图末尾追加一行 | 仍只装一张图。v1 加第 9 行变 1536×2080，升级 v2 时与注视冲突。v2 加第 11 行变 1536×2496。当前加载器不查图高，播放器仍跳过新增行。两者都违反参考规格的固定尺寸，不能指望严格读者接受。改成版本 3 也会被现有加载器拒绝。 |
| **独立可选文件（推荐）** | 在本地宠物目录下另建 `skyreach/`，放 `speaking.webp` 和／或 `listening.webp`。v1、v2 共用这套扩展，主图和清单不变。现有 Skyreach 只读清单指定的主图。 |

**建议的扩展顺序与回退**。每个文件为 1536×208 透明静态 WebP，沿用主图的 192×208 网格和支点。第 0 行 0–5 列放六帧，6–7 列透明。右栏是现有近似表现，扩展缺失时也保留。

| 顺序 | 触发、循环和退出 | 旧宠物或扩展不可用 |
|---|---|---|
| 1 说话 `speaking` | [Voice.Started](../src/Skyreach.App/ViewModels/OverlayViewModel.cs#L530-L547) 后且未暂停时循环开合嘴，每帧 120 毫秒。暂停即收口，恢复后重播。当前播放[完成、失败](../src/Skyreach.App/ViewModels/OverlayViewModel.cs#L1266-L1282)或[停止](../src/Skyreach.App/ViewModels/OverlayViewModel.cs#L1371-L1379)即退出，忽略上一条的迟到完成事件。只示意说话，不保证音节同步。 | `review`，审阅仅近似朗读 |
| 2 聆听 `listening` | [自由麦听到讲话](../src/Skyreach.App/ViewModels/OverlayViewModel.FreeMic.cs#L293)（`FreeMicHearing`）或[听写进入 Listening](../src/Skyreach.App/ViewModels/OverlayViewModel.cs#L922)时循环侧耳、点头，每帧 150 毫秒。两个条件都消失时退出。只开启自由麦或听写仍在 `Starting` 时不触发。 | `waiting`，征询输入仅近似聆听 |

**其余状态沿用标准动作。** [发送时](../src/Skyreach.App/ViewModels/OverlayViewModel.cs#L1066-L1072)就会置位 `IsReplyPending`，[回复结束时](../src/Skyreach.App/ViewModels/OverlayViewModel.cs#L1238-L1246)清除。整个请求期间和听写 `Finishing` 都用 `running` 表示处理，不另建 `thinking`。听写启动沿用 `waiting`。[Codex 获取音频时](../src/Skyreach.App/ViewModels/OverlayViewModel.Features.cs#L64-L73)可能提前置位 `IsReading`，[用户讲话时](../src/Skyreach.App/ViewModels/OverlayViewModel.FreeMic.cs#L68-L76)还会暂停播放。准备或暂停期间若仍由朗读分支主导，沿用 `review`，避免无声张嘴。

**实现边界**：保持拖动 > 错误 > 聆听或听写启动 > 朗读 > 处理 > 空闲及注视。抢占结束后按最新条件重选。视图模型需在同一分支内也响应播放起止、暂停恢复和听写阶段变化。加载器和播放器需分别校验扩展文件的解码、尺寸和有效帧，按动作切换图源与时长。缺图、损坏或空帧只回退对应动作。当前单放扩展图不会生效，直接传两个新动作名都会被 `Animate` 退回 idle。

## 单图制作流程

**分工**：Skyreach 负责发现目录、读取、裁帧和播放。[原型说明](pet-prototype/README.md)里的按需技能是提案。聊天设置工具能列出和选择已发现的宠物，不能从单图补帧、安装或点播动作。外部绘图工具可以辅助生成姿势，插件另有拼图、校验和预览脚本，均非本仓库的自动流程。下面用图层和网格即可完成。

1. **定稿一张母版。** 选有权使用、轮廓清楚的全身图。保留原图，另存分层文件。标记头身比、眼距、色板、描边粗细、光向和单侧饰物。被遮挡的脚、背面花纹先补一版，再固定下来。手绘可用蒙版分出主体，生成时要求原生透明背景。用黑白两种底色检查发丝、孔洞和半透明边缘，清掉底色与散点，导出时隐藏底层。
2. **固定画布和支点。** 建 192×208 的 RGBA 画布，例如在 x=96 画中线，y=192 画脚底线。先试站姿、举手、跳跃最高点和两侧最宽姿势，统一缩放至极端动作仍有透明余量。悬浮窗默认按比例底部居中画进 92×100 的区域。缩到这个尺寸检查眼神、轮廓和配饰，再定为 idle 首帧。不要逐帧自动裁边、居中或撑满。
3. **逐行做关键姿势，再补中间帧。** 复制母版，分层移动关节、耳尾和眼睑，以前后帧半透明叠看。站立脚不漂移，跑步留在格内，跳跃保留离地高度。每次生成都带同一母版及已确认的关键帧，记录模型、参数和提示词，逐帧修正脸、手脚数量、比例和服饰。只有角色对称时才整体镜像，镜像后保留时间顺序。

   可复用的单帧提示词示例：

   > 以附图定稿为准，保留奶油色口鼻、角色左肩蓝包、头身比、描边和左上光源。画 jumping 第 3 张（共 5 张），双脚离地到最高点，耳朵略滞后。固定正面镜头和相同角色尺寸，完整轮廓，透明背景，无地面、文字或格线。与附带的起跳帧保持连续。

4. **v2 单独做注视。** 保持身体支点，先画上、右、下、左，再补每两个主方向之间的三张。以屏幕正上方为 0°，顺时针每 22.5° 一张，按最近方向取整。第 9 行依次为 `0, 22.5, 45, 67.5, 90, 112.5, 135, 157.5`，第 10 行为 `180, 202.5, 225, 247.5, 270, 292.5, 315, 337.5`。检查 10 行末格到 9 行首格也连续。正视母版另放 0 行 6 列，不占方向格。
5. **拼一张静态图。** 每帧保留完整透明画布，按表从左到右放置。列 c、行 r 的左上角为 `(192×c, 208×r)`，无边框、间距或标题。导出带 alpha 的无损 WebP 或 PNG。动图预览单独保存，播放器不读取 GIF 等文件的时间轴。

| 版本 | 像素尺寸 | 网格 | 有效内容与留空 |
|---|---|---|---|
| v1 | 1536×1872 | 8×9 | 57 帧，剩余 15 格全透明 |
| v2 | 1536×2288 | 8×11 | 57 + 16 帧，另可放 1 张 neutral，其余 14 格全透明。省略 neutral 时共空 15 格 |

### Skyreach 本地可选的 3× 图集

3× 表示每边的像素数扩大三倍。版本号仍表示动作布局。两种分辨率共用帧序、时长、透明留白、neutral 规则和注视方向。

| `spriteVersionNumber` | 网格 | 标准 1×（每格 192×208） | Skyreach 3×（每格 576×624） |
|---|---|---|---|
| 1 | 8×9 | 1536×1872 | 4608×5616 |
| 2 | 8×11 | 1536×2288 | 4608×6864 |

- **制作**。从高分辨率母版导出 576×624 的透明帧。示例中线和脚底线变成 x=288、y=576。第 r 行、第 c 列左上角为 `(576×c, 624×r)`。v2 注视仍在第 9、10 行。放大旧图可验证布局，无法补出原图没有的细节。相同布局的解码像素数增至九倍。
- **打包**。保留标准包，另在 Skyreach 本地包中放一张 3× 静态 WebP 或 PNG。沿用 `spritesheet.webp` 可原样复用清单，换文件名则同步修改本地 `spritesheetPath`。不要填版本 3。ChatGPT Work Pets 0.1.10 新建或替换时仍使用标准 1× v2 图集，3× 不符合其尺寸要求。
- **识别与显示**。[FramePixels](../src/Skyreach.Core/Pets/PetCatalog.cs#L12-L18) 要求解码后的宽、高与清单版本同时匹配 3× 规格，否则沿用 1× 裁法。没有自动修复或任意倍率推断。设置缩略图、动作轮播和悬浮窗[共用裁帧坐标](../src/Skyreach.App/Controls/PetSprite.cs#L181-L198)。默认显示和滚轮范围仍为 92×100、70%–320%，最大控件为 294×320 个逻辑像素。

### 可选的本地拼图示例

把单帧命名为 `frames/行-列.png`（如 `frames/0-0.png`），在空的工作目录用 Python 3 和 Pillow 运行下面的片段。默认 v2、1×，自动复制首帧作 neutral。做 v1 时改 `version = 1`。拼本地 3× 时改 `scale = 3`，并提供对应尺寸的单帧。输出文件名需与清单一致。

```python
from pathlib import Path
from PIL import Image

version = 2
scale = 1
w, h = 192 * scale, 208 * scale
counts = [6, 8, 8, 4, 5, 8, 6, 6, 6] + ([8, 8] if version == 2 else [])
sheet = Image.new("RGBA", (8 * w, h * len(counts)))
for r, count in enumerate(counts):
    for c in range(count):
        path = Path("frames") / f"{r}-{c}.png"
        with Image.open(path) as src:
            frame = src.convert("RGBA")
        if frame.size != (w, h) or frame.getchannel("A").getextrema() != (0, 255):
            raise ValueError(f"检查尺寸、透明背景和实色主体 {path}")
        sheet.paste(frame, (w * c, h * r))
if version == 2:
    sheet.paste(sheet.crop((0, 0, w, h)), (w * 6, 0))
sheet.save("spritesheet.webp", lossless=True)
```

这里要求每帧同时有全透明和全不透明像素，便于发现空帧或白底。纯半透明设计可调整该自检。它不能判断方向、身份或动作质量。

## 清单、打包和导入

以下为 [Piplet 的实际清单](pet-prototype/piplet/pet.json)，可搭配[同目录图集](pet-prototype/piplet/spritesheet.webp)验证。制作自己的宠物时换成唯一的目录名、标识和显示名。

```json
{
  "id": "piplet",
  "displayName": "Piplet",
  "description": "A hatless apricot axolotl who delivers tiny letters.",
  "spriteVersionNumber": 2,
  "spritesheetPath": "spritesheet.webp"
}
```

- 保存为 UTF-8 的 `pet.json`，顶层为对象。Skyreach 使用区分大小写的字段名，省略 `displayName` 时用目录名，省略 `spritesheetPath` 时用 `spritesheet.webp`，PNG 需写明实际文件名。`id` 和 `description` 不参与选取和播放。版本用整数 1 或 2，缺省或写成字符串会按 v1 处理，其他可解析的整数被拒绝。不要依赖图高自动识别。
- [PetCatalog.Available / Load](../src/Skyreach.Core/Pets/PetCatalog.cs#L42-L78) 可按目录或直接按清单文件加载，但列表只扫描内置目录和[当前配置的 pets 目录](../src/Skyreach.Core/AppPaths.cs#L13)的直接子目录。分享时可以压缩整个 `piplet/` 文件夹，安装时先解压，确保最终是 `pets/piplet/pet.json` 和 `pets/piplet/spritesheet.webp`，避免双层目录。
- 在[设置 → 宠物](../src/Skyreach.App/Views/SettingsWindow.axaml#L740-L778)点「打开宠物文件夹」。Windows 默认是 `%APPDATA%\Skyreach\pets`，指定 `--config-dir` 时用该目录下的 `pets`。复制到新子目录，点「重新加载」，选新宠物。[选择后保存目录](../src/Skyreach.App/ViewModels/SettingsViewModel.cs#L720)，[重新加载](../src/Skyreach.App/ViewModels/SettingsViewModel.cs#L781-L788)尽量保留原选择。同路径换图时可先切到别的宠物再切回，触发路径变化。回滚时选回原宠物。
- **不出现或画错时**，先查文件层级、JSON、版本和文件名。[PetSprite.Load](../src/Skyreach.App/Controls/PetSprite.cs#L81-L108) 在路径为空或清单加载返回空时尝试内置 `feibi-jiubi`，两者都不可用则不画。清单只查图文件存在，不检查尺寸、透明度或缺帧。位图解码遇到代码捕获的异常会记警告，可能保留旧图或无图，不再尝试默认图。空格没有逐帧替补。

## 验收与实物对照

1. **先离线看图。** 按表裁格，检查有效格有主体、四角透明、格外无串色。按毫秒表逐行循环至少两遍，特别看末帧到首帧、左右脚滑动和跳跃落点。设置页选中宠物后会轮播九个动作，包括挥手、跳跃，v2 还会依次展示 16 个注视方向。检查首格缩略图、轮播和最大缩放下的边缘，确认没有串格或局部放大。注视帧可打乱顺序请人辨认方向，再核对格号。
2. **再看悬浮窗。** [设置缩略图](../src/Skyreach.App/ViewModels/SettingsViewModel.cs#L24-L41)只取第一格。分别测试左右拖、拖动中反向、松手，测试听写开始和收尾、等待回复、朗读及已有报错。拖动期间让原状态结束，松手应显示新状态。切换三种空闲模式，v2 在附近绕一圈、停 5 秒、移远，v1 应始终没有方向覆盖。
3. **核对仓库样本。** 实测 [10 个内置 WebP](../assets/pets/) 均为 RGBA。7 个 v1 为 1536×1872，例如 [firefly](../assets/pets/firefly/pet.json) 省略版本。[菲比](../assets/pets/feibi-jiubi/pet.json)、arona--legeling、citlali--zaytsevzy 为 v2，均为 1536×2288，0 行 6 列及 16 个方向格有可见像素。Piplet 同尺寸，方向齐全，neutral 为空。[rem--l1](../assets/pets/rem--l1/pet.json) 是 v1，0、4、7、8 行在规定帧数之外还有像素，播放时会跳过，制作新图仍按规格留空。
4. **仓库回归检查**可运行 `dotnet test tests/Skyreach.App.Tests --filter FullyQualifiedName~PetSpriteTests`。[已有测试](../tests/Skyreach.App.Tests/PetSpriteTests.cs#L238-L260)对 10 个内置宠物检查宽度、高度下限、基础动作每帧超过 1000 个全透明和 1000 个全不透明像素。它不替你检查新导入目录、方向格、所有空格或实际动作语义。
