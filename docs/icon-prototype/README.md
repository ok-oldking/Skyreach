# Skyreach 图标方案与全平台正式导出资源 (Icon Assets & Prototypes)

> **当前桌面端图标：02A 折带 S（2026-12-30 选定）**，见 [final-02a](final-02a/README.md)。`src/Skyreach.App/Assets/` 里的 `skyreach.ico`、`skyreach.png` 和 `skyreach.icns` 均由它生成。
> 下文是上一版飞机图标的记录，`export/` 里仍是飞机图标，仅作存档。

**上一版图标方案**：**方案 01 — 经典 45° 斜向起飞客机**（`concept-01-diagonal-takeoff.svg` / `concept-01-diagonal-takeoff.png`）。

已由 `concept-01-diagonal-takeoff.svg` 直接多倍超采样生成 **Windows、macOS、iOS、Android** 全套多分辨率生产图标，并写入桌面端正式资源目录 `src/Skyreach.App/Assets/` 与跨端导出目录 `docs/icon-prototype/export/`。

## 1. 桌面端与跨平台导出目录结构 (`docs/icon-prototype/export/`)

- **Windows**：
  - `src/Skyreach.App/Assets/skyreach.ico`（应用/窗口/托盘/安装包正式多帧 `.ico`：含 `16, 20, 24, 32, 40, 48, 64, 128, 256` px 帧）
  - `src/Skyreach.App/Assets/skyreach.png`（应用内关于页/设置页/引导窗使用的 `512×512` 圆角透明底 PNG）
  - `docs/icon-prototype/export/windows/skyreach.ico` 与 `app_icon.ico`（供 `skyreach-client` Windows 端直接复用）
  - `docs/icon-prototype/export/windows/icon-{16,32,48,64,128,256,512,1024}.png`
- **macOS**：
  - `src/Skyreach.App/Assets/skyreach.icns` 与 `docs/icon-prototype/export/macos/skyreach.icns`（Apple `.icns` 完整 10 槽位图标包：`icp4, ic11, icp5, ic12, ic07, ic13, ic08, ic14, ic09, ic10`）
  - `docs/icon-prototype/export/macos/AppIcon.appiconset/`（`16x16` 至 `512x512@2x` 共 10 张圆角投影 PNG + `Contents.json`）
- **iOS（供 `skyreach-client` 使用）**：
  - `docs/icon-prototype/export/ios/AppIcon.appiconset/`（覆盖 iPhone、iPad 与 `1024×1024` App Store 营销图标的全部 PNG + `Contents.json`，**全部为 24-bit RGB 无 Alpha 通道不透明 PNG**）
- **Android（供 `skyreach-client` 使用）**：
  - `docs/icon-prototype/export/android/res/mipmap-{mdpi,hdpi,xhdpi,xxhdpi,xxxhdpi}/`：`ic_launcher.png` 与 `ic_launcher_round.png`（`48, 72, 96, 144, 192` px）
  - `docs/icon-prototype/export/android/res/drawable-{mdpi,hdpi,xhdpi,xxhdpi,xxxhdpi}/`：Android 8.0+ 自适应图标 `ic_launcher_foreground.png`（108dp 安全区居中透明前景：`108, 162, 216, 324, 432` px）与 `ic_launcher_background.png`（天际宝蓝渐变与天青光晕背景层）
  - `docs/icon-prototype/export/android/res/mipmap-anydpi-v26/`：`ic_launcher.xml` 与 `ic_launcher_round.xml`
  - `docs/icon-prototype/export/android/res/values/ic_launcher_background.xml`
  - `docs/icon-prototype/export/android/playstore-icon-512.png`（Google Play 商店 `512×512` 全幅无透明底高分辨率图标）

---

## 2. 早期候选概念稿归档

| 编号 | 方案名称 | PNG 预览文件 | SVG 矢量源 | 状态 |
|---|---|---|---|---|
| **01** | **经典 45° 斜向起飞客机** | `concept-01-diagonal-takeoff.png` | `concept-01-diagonal-takeoff.svg` | 上一版图标 |
| 02 | 垂直冲天超音速三角翼喷气机 | `concept-02-supersonic-delta.png` | `concept-02-supersonic-delta.svg` | 候选归档 |
| 03 | 破云飞弧陡升公务喷气机 | `concept-03-banking-climb.png` | `concept-03-banking-climb.svg` | 候选归档 |
| 04 | 破晓地平线仰角起飞 | `concept-04-dawn-ascent.png` | `concept-04-dawn-ascent.svg` | 候选归档 |
| 05 | 极简冰白徽章 · 宝蓝天青喷气机 | `concept-05-light-wing-badge.png` | `concept-05-light-wing-badge.svg` | 候选归档 |
| 06 | 天际圆环突破 · 极简三角飞翼 | `concept-06-sky-portal-jet.png` | `concept-06-sky-portal-jet.svg` | 候选归档 |
