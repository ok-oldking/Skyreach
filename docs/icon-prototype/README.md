# Skyreach 图标概念预览方案 (Icon Prototypes)

本目录存放 Skyreach（Windows 桌面端及 iOS / Android 移动端）简化风格新图标的多款候选概念稿，仅用于**预览与选型**，尚未替换正式生产图标资源（如 `src/Skyreach.App/Assets/skyreach.ico` 与 `skyreach.png`）。

## 规格说明

- **PNG 预览图**：`1024 × 1024` 全幅无透明通道（Opaque RGB/RGBA alpha=255），可直接满足 Apple App Store / iOS 圆角矩形（Squircle）蒙版规范及 Google Play 图标底板要求。
- **SVG 矢量源文件**：`1024 × 1024` `viewBox` 独立矢量路径，选定方案后可直接导出 Windows 多尺寸 `.ico`（16 / 24 / 32 / 48 / 64 / 256 px）、Avalonia 窗口图标及 Android Adaptive Icon 前景/背景分层资源。
- **多尺寸总览对比图**：`comparison-sheet.png` 同时模拟了 iOS 圆角方形大图标（260 px）、桌面启动图标（64 px）以及 Windows 深色/浅色任务栏实寸（32 px 与 16 px）辨识度。

## 候选方案列表

| 编号 | 方案名称 | PNG 预览文件 | SVG 矢量源 | 视角与配色特点 |
|---|---|---|---|---|
| 01 | 经典 45° 斜向起飞客机 | `concept-01-diagonal-takeoff.png` | `concept-01-diagonal-takeoff.svg` | 45° 右上爬升俯视剪影，天际宝蓝渐变底 + 纯白机身与天青双尾迹 |
| 02 | 垂直冲天超音速三角翼喷气机 | `concept-02-supersonic-delta.png` | `concept-02-supersonic-delta.svg` | 90° 垂直冲天双三角翼喷气机，深空夜幕蓝底 + 传承原版左白右青双色分面与尾焰 |
| 03 | 破云飞弧陡升公务喷气机 | `concept-03-banking-climb.png` | `concept-03-banking-climb.svg` | 大后掠翼高仰角爬升剪影，亮天青至深海蓝渐变 + 抛物线上升轨迹飞弧 |
| 04 | 破晓地平线仰角起飞 | `concept-04-dawn-ascent.png` | `concept-04-dawn-ascent.svg` | 26° 侧视仰角离地起飞剪影，晨曦暖金至深空靛蓝天际 + 弧形地平线光带 |
| 05 | 极简冰白徽章 · 宝蓝天青喷气机 | `concept-05-light-wing-badge.png` | `concept-05-light-wing-badge.svg` | 全幅冰白微渐变底 + 高对比宝蓝双色机身与天青尾翼，深色任务栏辨识度极高 |
| 06 | 天际圆环突破 · 极简三角飞翼 | `concept-06-sky-portal-jet.png` | `concept-06-sky-portal-jet.svg` | 深海青蓝底 + 宽开口天青光环与无冗余极简三角翼喷气机穿环而出 |
