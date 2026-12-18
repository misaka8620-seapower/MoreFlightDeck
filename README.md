# MoreFlightDeck — Flight Deck Ops

[English](#english) | [中文](#中文)

## English

Source code of the Sea Power AnchorChain mod `FlightDeckOpsMod`.

Turns the vanilla timer-based flight deck into a spatial one: aircraft come up from the hangar empty (no loadout), park at a staging spot, get wings spread / refuelled / armed at a servicing spot, then launch. Only applies to ships whose vessel ini has a `DeckOps` token in the `[FlightDeck]` section.

Includes: elevator standby, three-zone operations (refuel / servicing / storage), 2-minute landing cooldown with a recovery button, automatic air-wing scheduling, an in-game panel embedded in the vanilla flight deck window, and Chinese / English language files.

### Requirements

- A legitimate copy of [Sea Power](https://store.steampowered.com/app/1286220/) (≥ 0.9.0)
- The BepInEx and Harmony that ship with the game (`BepInEx/core/0Harmony.dll`)
- [AnchorChain](https://steamcommunity.com/sharedfiles/filedetails/?id=3380210757) mod framework (Workshop id `3380210757`); the plugins are loaded through it

### Installation

Copy the compiled `FlightDeckOpsMod.dll` and the resource files in this repository to:

```
Sea Power_Data/StreamingAssets/MoreFlightDeck/
```

That is: `FlightDeckOpsMod.dll`, `_info.ini`, `flightdeckops.cfg`, `language_cn/`, `language_en/`.
(`flightdeckops.cfg` is generated with defaults on first run; override as needed.)

### Building

Requires .NET SDK 8.0 or newer.

The `.csproj` file looks for the game under the standard Steam path:

```
C:\Program Files (x86)\Steam\steamapps\common\Sea Power
```

If the game is installed elsewhere, create a `Directory.Build.props` in the **repository root** (it is listed in `.gitignore` and will not be committed):

```xml
<Project>
  <PropertyGroup>
    <SeaPowerDir>D:\SteamLibrary\steamapps\common\Sea Power</SeaPowerDir>
    <AnchorChainDir>D:\SteamLibrary\steamapps\workshop\content\1286220\3380210757</AnchorChainDir>
  </PropertyGroup>
</Project>
```

You can also set the environment variables `SeaPowerDir` / `AnchorChainDir`, or pass `-p:SeaPowerDir=...` on the command line.

Build (Release output at `FlightDeckOps/bin/Release/netstandard2.1/FlightDeckOpsMod.dll`):

```bash
dotnet build FlightDeckOps/FlightDeckOps.csproj -c Release
```

### License

[MIT](LICENSE)

## 中文

Sea Power 的 AnchorChain 模组 `FlightDeckOpsMod` 的源代码。

把原版"纯计时"的飞行甲板空间化：飞机空载（不指定挂载）从机库升上甲板，先在存放位等待，再到整备位展开机翼、加油、挂弹，最后弹射/滑跑起飞。只对舰船 ini 的 `[FlightDeck]` 段带 `DeckOps` 词条的舰船生效。

包含：升降机待命、三区作业（加油 / 整备 / 存放）、降落 2 分钟冷却与回收按钮、自动空勤调度、面板（植入原版飞行甲板窗口）、语言文件（中 / 英）。

### 依赖

- 正版 [Sea Power](https://store.steampowered.com/app/1286220/) 游戏本体（≥ 0.9.0）
- 游戏目录内的 BepInEx 与 Harmony（`BepInEx/core/0Harmony.dll`）
- [AnchorChain](https://steamcommunity.com/sharedfiles/filedetails/?id=3380210757) 模组框架（创意工坊 id `3380210757`），插件通过它加载

### 安装

将编译好的 `FlightDeckOpsMod.dll` 和仓库里的资源复制到：

```
Sea Power_Data/StreamingAssets/MoreFlightDeck/
```

也就是：`FlightDeckOpsMod.dll`、`_info.ini`、`flightdeckops.cfg`、`language_cn/`、`language_en/`。
（`flightdeckops.cfg` 首次运行会自动生成默认值，按需覆盖即可。）

### 构建

需要 .NET SDK 8.0 或更新版本。

本仓库的 `.csproj` 默认按 Steam 标准安装路径查找游戏：

```
C:\Program Files (x86)\Steam\steamapps\common\Sea Power
```

如果游戏装在其他位置，请在**仓库根目录**创建 `Directory.Build.props`（已加入 `.gitignore`，不会被提交）：

```xml
<Project>
  <PropertyGroup>
    <SeaPowerDir>D:\SteamLibrary\steamapps\common\Sea Power</SeaPowerDir>
    <AnchorChainDir>D:\SteamLibrary\steamapps\workshop\content\1286220\3380210757</AnchorChainDir>
  </PropertyGroup>
</Project>
```

也可以改用环境变量 `SeaPowerDir` / `AnchorChainDir`，或命令行 `-p:SeaPowerDir=...`。

编译（Release 产物在 `FlightDeckOps/bin/Release/netstandard2.1/FlightDeckOpsMod.dll`）：

```bash
dotnet build FlightDeckOps/FlightDeckOps.csproj -c Release
```

### 许可

[MIT](LICENSE)
