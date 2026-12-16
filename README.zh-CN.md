# NeoXtractorSharp

[English](README.md) | **简体中文** | [日本語](README.ja.md)

![.NET](https://img.shields.io/badge/.NET-11.0-512BD4)
![GitHub Actions Workflow Status](https://img.shields.io/github/actions/workflow/status/NeoXtractor/NeoXtractorSharp/self-contained-release.yml)
![License](https://img.shields.io/badge/license-AGPL--3.0-blue)

用于解包、查看和转换网易 NeoX 引擎游戏 NPK 归档的 C# / .NET 工具。

本项目是 [NeoXtractor](https://github.com/NeoXtractor/NeoXtractor) 的 C# 重写版本。解析内核、命令行和桌面界面全部使用 .NET 重新实现；各游戏的专有格式放在插件里，核心库不依赖任何单一游戏。

本项目仍处于早期阶段，欢迎任何帮助！如果你想添加功能或修复问题，随时可以提交 Pull Request 或 Fork 本仓库。

## 下载

在 [GitHub Releases](https://github.com/NeoXtractor/NeoXtractorSharp/releases) 下载最新版本。

### 最新构建

如果你不想等待正式发布，可以到 [Actions](https://github.com/NeoXtractor/NeoXtractorSharp/actions) 页面查看自动构建列表。

找到需要的构建，点进去在 **Artifacts** 区域下载。

## 使用

### 图形界面

1. 运行 `NeoXtractor.Gui.exe`（或 `dotnet run --project src/NeoXtractor.Gui`）启动桌面程序。
2. 在游戏选择器中选中游戏。该选择决定由哪个插件负责路径映射和游戏专用解码。
3. 部分游戏的 NPK（EXPK）需要设置 XOR 密钥或 AES 密钥。可通过配置 JSON 提供，或直接选用已安装插件自带的配置。
4. 打开 NPK 文件。

主窗口分为两部分：文件列表区和预览区。

在文件列表区可以：

- 选择当前游戏 / 配置

  注意：每次切换游戏，当前已加载的归档都会被卸载。

- 筛选归档内的条目
- 查看归档的文件列表

右键选中的条目即可操作，目前支持：

- 导出所有选中条目
- 用指定查看器打开选中条目（纹理、音频、视频、模型、Cocos、代码、十六进制、PYC）
- 以原始字节导出选中条目

### VFS 路径恢复（WPK）

IDX/WPK 归档中存储的是哈希名。当游戏提供 THFB 名称表和 `path_index.bin` 时，界面会在打开时恢复原始 VFS 路径，条目将以真实名称而非哈希显示。恢复默认开启；缺少这些表时名称保持哈希形式。

路径索引是一个紧凑的 `NXZ1` 容器（magic、构建时间、原始长度，之后是 Zstandard 帧），内部是 `NXTR` 表，记录 `xxh32(相对路径, seed 163)` 到原始路径的映射。

### 命令行

```bash
# 查看信息与列表
neoxtractor-cli info    <archive>
neoxtractor-cli list    <archive> --filter *.png

# 导出全部或筛选后的条目
neoxtractor-cli extract <archive> -o out --filter *.png

# 单文件转换
neoxtractor-cli image   <texture|archive> -o out.png --ext png
neoxtractor-cli audio   <wem|bnk|fsb> -o out --target ogg
neoxtractor-cli nbs     <nbs> -o out.mkv --to mkv
neoxtractor-cli mesh    <mesh> --game identity_v -o out.gltf --format gltf
neoxtractor-cli bindict <pyc> -o out.txt --json

# 索引工具
neoxtractor-cli pathindex  build <dir> -o path_index.bin
neoxtractor-cli wwiseindex info  <bin>
neoxtractor-cli selftest --vectors vectors.json
```

完整命令与参数见 `neoxtractor-cli --help`。

常用选项：

| 选项 | 说明 |
| --- | --- |
| `--game <id>` | 使用已安装插件提供的游戏配置 |
| `--config <json>` | 游戏配置 JSON（XOR/AES 密钥、名称映射） |
| `--xor-key <uint>` | 覆盖 BASIC_XOR 解密密钥 |
| `--filter <glob>` | 按文件名筛选条目 |
| `--raw` | 导出格式转换前的源数据。容器层可能已完成解密和解压。 |
| `--merge-counterpart` | 叠加基础包 / 热更包的对应 IDX（仅 WPK） |
| `--restore-paths` | 从 THFB + `path_index.bin` 恢复原始 VFS 路径（仅 WPK） |
| `--log-level <level>` | `Debug` / `Info` / `Warning` / `Error` / `Critical` |

同一批次的多个文件写入同一路径时，按导出顺序，最后一个文件保留原名，前面的文件按序号添加后缀，例如 `skybox~76.mtl`。原目标路径上已有的文件仍可能被覆盖，自动生成的文件名会避开已占用的路径。

### 支持的游戏

| 游戏 ID | 游戏 | 插件 |
| --- | --- | --- |
| `identity_v` | Identity V（第五人格） | `IdentityV` + `IdentityV.Ui` |
| `eggyparty` | EggyParty（蛋仔派对） | `EggyParty` |
| `hpma` | Harry Potter: Magic Awakened | `Hpma` |
| `lifeafter` | LifeAfter（明日之后） | `LifeAfter` |
| `infla_new` | Infinite Lagrange - 移动端（无尽的拉格朗日） | `InflaNew` |
| `infla_pc` | Infinite Lagrange - PC（无尽的拉格朗日） | `InflaNew` |
| `infla_res` | Infinite Lagrange - Res（无尽的拉格朗日） | `InflaNew` |
| `omy_omrc` | Onmyoji（阴阳师） | `OmyOmrc` |
| `smc` | Super Mecha Champions（机动都市阿尔法） | `Smc` |
| `stzb` | Infinite Borders | `Stzb` |
| `wj` | Westward Journey（梦幻西游） | `Wj` |
| `generic` | 通用回退 | `Generic` |

选择 `Infinite Borders`（`--game stzb`）打开 NPK。游戏程序集位于 `assembly.npk`，运行库位于 `runtime.npk`。将 `res/_all_res_file.bin` 或 `_all_res_file.bin` 放在包所在目录即可恢复已知路径。加 `--raw` 可保留 NPK 解压后的原始 DLL 字节。模型转换示例为 `mesh model.mesh --game stzb --format gltf`。

选择 `Infinite Borders - Res`（命令行：`--game stzb_res`），使用原来的 Open 入口选择 RES 散文件目录。不支持单独打开 DLL 或 APK；Raw 导出保留原始字节。 普通导出先识别明文，再尝试已知 XOR，仅在候选通过受支持的格式校验时才解码。不能确认的文件原样保留，不视为明文。

将目录传给 `info`、`list`、`extract`。未提供散文件解码器的插件保留原始内容。`infla_new` 也支持单个散文件，原有 `infla_res` 配置仍可用。使用 `--raw` 导出原始数据。

游戏插件在构造函数或 `Initialize` 中用 `RegisterCapability<T>` 显式注册每项能力。插件自身实现 `IFolderArchiveProvider` 时，调用 `RegisterCapability<IFolderArchiveProvider>(this)`。CLI 命令统一注册为 `IReadOnlyList<IGameCommand>`，路径映射注册为 `IGameMappingSupport`。旧插件请将虚属性和全局映射注册迁移到上述接口，再用当前 Core 重新编译。

## 开发

构建需要 [.NET 11 SDK](https://dotnet.microsoft.com/download)。视频播放依赖 LibVLC：Windows 和 macOS 通过 NuGet 提供运行时，Linux 需要安装系统 `libvlc`。

1. 构建解决方案

```bash
dotnet build NeoXtractor.slnx -c Release
```

2. 运行图形界面

```bash
dotnet run --project src/NeoXtractor.Gui -c Release
```

3. 运行命令行

```bash
dotnet run --project src/NeoXtractor.Cli -c Release -- list <archive>
```

插件项目在构建时被复制到输出的 `plugins/` 目录，并在运行时加载，因此宿主不会在编译期引用它们。

仓库结构：

```
src/
  NeoXtractor.Core/             归档读取、解码器、映射契约
  NeoXtractor.Cli/              命令行入口
  NeoXtractor.Gui/              Avalonia 桌面程序与查看器
  NeoXtractor.Gui.Abstractions/ 桌面扩展契约
  NeoXtractor.Plugin/           各游戏插件与 Identity V 桌面扩展
```

修改代码前请阅读 [AGENTS.md](AGENTS.md)：其中定义了架构边界、编码与注释规范以及变更流程。

## 有问题？

请在 [issue tracker](https://github.com/NeoXtractor/NeoXtractorSharp/issues) 提交 issue。

## 致谢

**NeoX 是网易自研的游戏引擎。**

**NeoXtractor 与网易无任何隶属关系。**

本工具仅用于学习研究目的。

第三方组件遵循各自许可证，详见 [`licenses/`](licenses)（LibVLC LGPL-2.1-or-later、ww2ogg）。本项目以 [AGPL-3.0](LICENSE) 发布。

Platinum ADPCM 解码器参考了 [vgmstream](https://github.com/vgmstream/vgmstream) 的实现。GUI 和 CLI 均附带 [vgmstream 许可证](licenses/LICENSE.vgmstream.txt)。
