# Skyreach 正式图标：02A 折带 S

按 [02A 原图](../flow-02-variants/02a-lighter-fold.png)重绘的矢量图标，轮廓和配色不变。

- `skyreach-mark.svg`：透明底的 S。
- `skyreach-tile.svg`：白色圆角底块版本，Windows 图标用这一版。底块让深蓝斜带在深色任务栏上也看得清，细边让底块在浅色背景上也有轮廓。
- `check-sheet.png`：从成品 ICO 读回的各尺寸，上半为浅色背景，下半为深色背景；第一行是实际像素，第二行左侧放大 8 倍。
- `build-icons.cs`：几何和颜色的唯一来源。在仓库根目录运行 `dotnet run docs/icon-prototype/final-02a/build-icons.cs`，会重新生成以上文件和 `src/Skyreach.App/Assets/` 里的三个图标文件，并与原图比对。

ICO 含 16、20、24、30、32、36、40、48、60、64、72、80、96、128、256 像素。96 像素及以下按整像素对齐 S 的左右竖边，多数小尺寸的 S 略大；48 像素以下省略折角处的细小阴影。
