# AGENTS.md

本文档面向 AI 编码助手与新加入的开发者，描述 Encodex 项目的整体情况与版本发布流程。

## 1. 项目概况

**Encodex** 是一个 Windows 桌面工具，用于批量扫描项目文件夹中的文本文件、自动检测其编码（BOM / 空字节启发式 / Ude 统计检测），并统一转换为目标编码（UTF-8 带/无 BOM、UTF-16/32 LE/BE、GBK/GB2312/GB18030、Big5、EUC-KR、Shift-JIS、ASCII、ISO-8859-1，共 14 种）。

### 技术栈

- **.NET Framework 4.8.1**（SDK 风格 csproj，目标框架 `net481`），仅面向 Windows
- **WPF + WPF-UI（Fluent 风格）** 界面，MVVM 模式（CommunityToolkit.Mvvm）
- 核心依赖均为 NuGet `PackageReference`，版本号使用通配符（`8.*` / `4.*` 等）：
  `CommunityToolkit.Mvvm`、`System.Text.Json`、`System.Text.Encoding.CodePages`、`Ude.NetStandard`、`WPF-UI`
- 测试框架：xUnit（测试项目位于 `Test/`，程序集名仍为 `Encodex.Tests`）
- 无 CI/CD，本地 Visual Studio / `dotnet` CLI 构建

### 解决方案结构

```
Encodex.slnx
├── Encodex/                  主程序（WinExe）
│   ├── Models/               ConversionStatus、EncodingOption、ExtensionOption、ExtensionGroup、
│   │                         FileConversionItem、ReportSection、RangeObservableCollection（批量填充）
│   ├── Services/             FileScanner（扫描）、EncodingDetector（检测）、EncodingConverter（并发转换）、
│   │                         ExtensionProfile（扩展名配置）、AppSettingsStore（设置持久化）、
│   │                         PathHelper、AppUpdateService（联网更新）、CliRunner（--cli 无头模式）
│   ├── ViewModels/           MainViewModel（驱动全部界面行为）
│   ├── Resources/            Strings.resx + Res.cs（全部用户可见文案，见「关键约定」）
│   ├── MainWindow.xaml(.cs)  主界面（四个 Tab：配置 → 文件列表 → 转换 → 报告）
│   ├── PreviewWindow.xaml(.cs)  转换前编码预览对话框
│   ├── AddExtensionDialog.xaml(.cs)  自定义扩展名输入框
│   ├── App.xaml(.cs)         启动入口：注册编码提供程序、恢复主题、识别 --cli 分支、单实例 Mutex
│   └── AssemblyInfo.cs       程序集元数据；版本号唯一来源（见第 3 节）
├── Encodex.Updater/          独立更新器（net481，被主程序 ProjectReference 编译进输出目录）
│   └── AssemblyInfo.cs       InternalsVisibleTo("Encodex.Tests")
└── Test/                     xUnit 测试，经 ProjectReference 引用主项目（传递引用含 Updater）
                              （目录名 Test，程序集名保持 Encodex.Tests：InternalsVisibleTo 依赖它）
```

### 关键约定

- 版本号**只维护在** `AssemblyInfo.cs` 的 `AssemblyVersion` / `AssemblyFileVersion`，未使用自动版本注入。
- 用户设置存放在 `%APPDATA%\Encodex\settings.json`（不在程序目录），覆盖式更新不会丢失用户配置；
  内容含主题、上次源文件夹、目标编码 DisplayName、扩展名勾选；`Save` 为原子写（.tmp + `File.Replace`）。
  落盘时机：扫描时、主题切换时，以及窗口 `Closing` 时（`MainWindow` 的 `Closing` 事件调用
  `MainViewModel.SaveSettings`）——用户改完直接关窗也不会丢配置。
- **所有用户可见文案**必须放在 `Resources/Strings.resx`，经 `Res` 静态类访问（XAML 用 `{x:Static r:Res.XXX}`，
  xmlns:r="clr-namespace:Encodex.Resources"）；默认中文，新增语言只需添加语言变体 .resx。
  例外：`Encodex.Updater` 是独立程序集，无法引用 `Res`，其弹窗文案保持硬编码中文。
- 主项目通过 `Compile Remove` 排除 `Test/**` 与 `Encodex.Updater/**`；Updater 通过 `ProjectReference` 编译进主程序输出目录。
- `EncodingConverter.ConvertAsync` 并发转换（SemaphoreSlim 上限 8，常量 `EncodingConverter.MaxConcurrency`，
  扫描检测、备份、未匹配文件复制复用同一上限），各文件相互独立；原地覆盖模式（`overwriteInPlace`）
  先并发全量备份到 `%TEMP%\Encodex-backup-<时间戳>` 再写回，备份目录随报告展示，报告页提供「删除备份」
  入口（`MainViewModel.DeleteBackup`，该目录不会被自动清理）。
- 转换/复制后保留源文件时间戳；原地模式因源文件已被替换，时间戳在改写前捕获（`TryCaptureTimestamps` /
  `ApplyTimestamps`）；覆盖替换走 `TryReplaceFile`（internal，可单测）：**必须传入备份名**——`File.Replace`
  的 `ERROR_UNABLE_TO_MOVE_REPLACEMENT`(1176) 在备份名为 null 时会把目标摘除且不可恢复，传了备份名才可
  从 `*.encx-bak` 回滚。临时文件与备份文件都由 `MakeScratchPath` 生成（目标同目录 + 随机后缀：同卷是
  `File.Replace` 的前提，随机后缀避免覆盖项目中真实的 `*.tmp` 并满足"备份文件不能已存在"）。`ConvertOneAsync`
  用 `keepTemp` 标志控制清理：仅当替换失败且目标确认丢失时保留临时文件并提示路径（`Res.Conv_TempKept`），
  已回滚则报 `Res.Conv_ReplaceFailed`；其余路径（取消、解码失败等）照常清理。
- **重复转换安全**：原地转换成功后自动重新检测被改写文件的编码（`MainViewModel.RefreshDetectedEncodingsAsync`，
  仅 `overwriteInPlace`、仅 `Success` 项、后台线程执行）；刷新失败则置 `HasConverted` 锁定「执行转换」
  （`CanConvert`）直至重新扫描。`Reset` 会清空 `_unmatchedFiles` / `HasConverted` / `IsOverwriteInPlace` / `SelectedFileItem`。
- **纯 ASCII 与 UTF-8 无 BOM 的字节同一性**：无 BOM 且全部字节均 `< 0x80`（无 NUL）的文本字节序列既是
  US-ASCII 也是合法 UTF-8；`EncodingDetector` 按契约返回 `us-ascii`（CP 20127），即使刚成功转为 UTF-8 无 BOM，
  重扫仍显示 `us-ascii`（含非 ASCII 字符时才显示 `UTF-8 (无 BOM)`）。不要把 `AsciiName` 改成 `UTF-8 (无 BOM)`，
  它是检测、手动纠错下拉框与 `ResolveName` 共用的源编码键。转换器对「目标 UTF-8 无 BOM 且解码文本仅含非 NUL
  ASCII 字符」在 `StatusMessage`（详情列/报告）写明兼容说明。报告页「扫描结果目录」走 `ScanOutputCommand`
  扫描 `Summary.OutputPath`；「返回配置（重置列表）」才走 `ResetCommand`（不自动扫描任何目录）。
- **防乱码第一原则（检测与转换的硬性契约，改动前必读）**：
  - 检测（`EncodingDetector`）：BOM 优先 → 含 NUL 走严格 UTF-32/16 + 文本门限（不过则判 `IsBinary`，绝不改写）→ 纯 ASCII
    返回 `"us-ascii"` → 其余非 NUL 文本走**多候选严格解码 + 语言/字频均分打分 + 按非 ASCII 字节证据量缩放的 Ude 先验**。
    **绝不直接信任 Ude 的单一结果**（Ude 会把 GBK 的 `°`（`A1 E3`）误判成 `IBM866` 解出西里尔 `бу`，转 UTF-8 为 `D0 B1 D1 83`，
    在 GBK 编辑器里显示为 `斜褍`；也会把短 `中文` 判成 `KOI8-R`、把短韩文判成 `KOI8-R`/`windows-1252`、把一些 GBK 字误判成 UTF-8）。
    - 打分要素：常用汉字字频（`TopChineseChars` 3.6 > `CommonHanzi` 2.7 > 生僻 1.0）、韩文常用音节（`CommonKoreanSyllables` 3.6 > 随机音节 2.0）、
      中文常用标点、拉丁符号/货币/引号/破折号（`©` `£` `€` `·` `—` `“”` `«»` `×` `÷` `½` `§` 等）、标准希腊字母、希伯来/阿拉伯/泰文区块；
      西里尔只承认常用俄/乌/白俄字母（古西里尔字母属误读签名），并要求元音比例与非 ASCII 字符中西里尔占比 ≥70% 且无古西里尔字母。
    - 候选：核心 UTF-8/GBK/GB18030/Big5/Shift-JIS/EUC-KR/EUC-JP/windows-1252/iso-8859-1；**windows-1251 与 IBM866 始终参与竞争**
      （Ude 对短俄文常报 `x-mac-cyrillic` 等错误名字，不能因此漏掉 cp1251/cp866）；其他允许码页仅在 Ude 报告且置信度 ≥0.5 时加入。
      排除 `HZ-GB-2312`/`ISO-2022-*`/`UTF-7`/`x-*` 等状态转义或未知编码。
    - UTF-8 快路径：严格 UTF-8 且含 ≥1 个 3 字节/增补字符并得分 ≥2.5 直接判 UTF-8；仅 2 字节 UTF-8 需 Ude=UTF-8（≥0.45）且得分 ≥1.5，
      同时拒绝“主要是古西里尔/组合字符”的假 UTF-8，且希伯来/阿拉伯占主导时要求 Ude 置信度 ≥0.7（真实 UTF-8 希伯来/阿拉伯 Ude 为 0.94–1.0，
      GBK 偶然碰撞只有 ~0.5）。
    - 安全兜底：最佳候选总分低于阈值（Ude 有结果 1.2，Ude 无结果 2.5）或全部候选严格解码失败时，不猜编码：
      前者返回 `EncodingName = null`（未知，非二进制 → 转换器报 Failed 且不改源文件），后者返回 `IsBinary = true`。
    - 检测器能输出的所有名字都在 `EncodingDetector.AllDetectedEncodingNames`（也是 `MainViewModel.AvailableDetectedEncodings`）中且能被 `ResolveName` 解析。
  - 采样：`Detect(string)`/`Detect(byte[])` 在头部 64KB 为纯 ASCII 且内容更大时，从 64KB 后、中点、末尾各补采最多 16KB 切片；
    每个切片**单独**按候选编码严格解码（起点尝试跳过 0–3 字节找对齐，末尾切片 flush=true 拒绝截断残字节），再用 `\n` 拼接已解码文本打分——
    绝不能把原始切片直接拼成一个字节数组送严格解码（切片边界切断多字节字符会淘汰正确候选，导致误判为 windows-1252）。两个 `Detect` 重载行为必须一致。
  - 转换（`EncodingConverter.ConvertOneAsync`）：
    - 解码前**从字节流精确跳过物理 BOM 长度**（`GetPhysicalBomLength`），防止 `EF BB BF` 被 Latin-1 解成 `ï»¿` 写进正文；
      目标 BOM 只由目标编码 `GetPreamble()` 决定。
    - 同编码跳过（`Skipped`）前必须用 `IsStreamDecodableAsync` 对**全文严格解码验证**（拒绝 C0/C1 非空白控制字符比例异常与 NUL 字符），
      禁止把标错编码的文件盲目原样复制。
    - 非 UTF-16/32 源出现 NUL 字符（`U+0000`）视为解码失败（防 UTF-16/二进制被误当单字节文本写入 NUL）。
    - **解码失败 / 目标编码无法表示 / 非空非二进制但源编码未知：一律 `Status = Failed`、计入 `summary.Failed`（CLI 退出码为 1），
      原地模式不改源文件，非原地模式绝不把未转换源字节复制进输出目录**（也绝不覆盖输出目录已有同名文件）。报告页失败区自动展开。
    - 二进制跳过由 `IsSkippedBinary(item)`（`item.IsBinary` 且无有效手动编码）统一判定：备份条件与改写条件共用同一谓词——
      扫描误判为二进制但用户手动指定了编码的文件**会先备份再改写**；纯二进制文件跳过且在非原地输出树中原样复制。
    - 空文件（0 字节）即使 `DetectedEncoding == null` 也按 `Skipped`（`Res.Conv_EmptyFile`）处理，不算失败。
  - 预览（`PreviewWindow`）与转换同口径：剥离物理 BOM 字节后用严格解码 `GetChars(flush: false)`，目标 HexDump 包含目标 `GetPreamble()`。
  - `FileConversionItem.DetectedEncoding` 与 `TargetEncoding` 是 `[ObservableProperty]`（手动纠错与原地改写后刷新必须通知 UI）。
- 扩展名校验统一走纯函数 `ExtensionProfile.TryNormalize`（共享于 `MainViewModel.TryAddExtension` 与 CLI），
  去重以 `ExtensionOptions` 为准，不再有第二份易失同步的 profile 状态；`Matches` 用大小写不敏感的
  `HashSet` 常数级查找；`FileScanner.SkippedDirectories` 同样是 `HashSet`。
- **文件列表按文件夹批量勾选/取消**：核心逻辑在 `MainViewModel.SetRelativeFolderFilesSelected`（相对源目录的
  文件夹路径，`""`/`.` 表示源根目录）与 `TryGetRelativeFolderUnderSource`（拒绝源目录外路径）；匹配统一
  规范化 `/`→`\`、忽略大小写并按目录段边界判断（`src` 不得匹配 `src2`）。右键行菜单通过行 `Tag`（绑定所属
  `DataGrid.DataContext`；不要在 `RowStyle` 内 `x:Reference` 外层 `FilesGrid`，WPF 会报循环依赖）桥接 VM 的 4 个
  文件夹勾选命令；工具栏「取消指定文件夹…」走文件夹选择框 + YesNoCancel 子目录范围确认。
  右键选行用 `FilesGrid.AddHandler(Mouse.PreviewMouseDownEvent, ..., handledEventsToo: true)` 并判断
  `e.ChangedButton == MouseButton.Right`：WPF 的 `PreviewMouseRightButtonDownEvent` 是 `Direct` 路由事件，
  在子元素上触发不会传递到 `DataGrid`，订阅它会导致容器右键处理器永远不执行。
- 大目录扫描列表用 `RangeObservableCollection<FileConversionItem>` 的 `AddRange` 一次填充（单次 UI 通知）。
- GUI 单实例：`App.xaml.cs` 在 **`--cli` 早返回之后**创建 `Local\Encodex-SingleInstance` Mutex，无头 CLI/脚本不受限。
- 检测编码可在文件列表手动纠正（DataGrid 可编辑列，候选见 `MainViewModel.AvailableDetectedEncodings`）。
- 目标机器需预装 .NET Framework 4.8.1 运行时（框架依赖部署，不支持单文件发布）。

## 2. 联网更新机制

采用 **update.xml 清单 + 独立更新器 + zip 整目录覆盖** 方案：

```
用户点击 🔄 检查更新
  → AppUpdateService 拉取 update.xml，比较版本
  → 发现新版：提示 → 下载 zip 到 %TEMP%（状态栏显示百分比）→ SHA-256 校验（大小写不敏感）
  → 启动 Encodex.Updater.exe（参数：主进程PID、zip路径、安装目录、sha256）后退出
  → Updater 等待主进程退出（文件锁释放）→ 二次校验 SHA-256 → 解压到同级暂存目录
  → 逐文件原子替换（原文件保留为 *.upd-old）；任一步失败整体回滚 → 重启主程序
```

三个组成部分：

| 组件 | 位置 | 职责 |
|---|---|---|
| `update.xml` | 仓库根目录，经 `raw.githubusercontent.com` 公开访问 | 声明最新版本号、下载链接、SHA-256、是否强制更新、更新日志；每次发版由打包脚本重写 |
| `AppUpdateService` | `Services/AppUpdateService.cs` | 拉取并解析清单、版本比较、下载校验（进度 `IProgress<DownloadProgress>`）、启动 Updater。清单地址为常量 `DefaultManifestUrl`，仓库迁移时需同步修改；`HttpClient` 可注入（测试用）。**下载 URL 强制 https**（拒绝时抛 `Res.Upd_InsecureUrl`）；清单地址本身不受限（本地测试用 http） |
| `Encodex.Updater.exe` | `Encodex.Updater/Program.cs` | 进程退出等待、SHA-256 二次校验（`VerifySha256`，与解压复用同一已打开句柄，关闭校验与使用之间的替换窗口）、解压到安装目录**同级暂存目录**（路径穿越防护在 `ResolveEntryPath`）、逐文件 `File.Replace` 原子替换 + `.upd-old` 备份、**任一步失败整体回滚**、重启主程序 |

注意事项：

- 运行中的 exe 无法覆盖自身，故替换必须由独立的 Updater 进程完成；zip 必须整目录包含 exe、全部依赖 DLL、`Encodex.exe.config` 与 `Encodex.Updater.exe`。
- **参数引号陷阱**：`AppContext.BaseDirectory` 以 `\` 结尾，直接拼 `"..."` 会让尾部 `\"` 被命令行解析器当作转义引号导致 Updater 收到损坏参数；启动 Updater 必须走 `AppUpdateService.QuoteWindowsArgument`（有回归测试）。
- **Updater 第 4 个参数 sha256 可选（向后兼容）**：`args.Length < 3` 守卫保留，旧版主程序仍可启动新 Updater；缺省时 `VerifySha256` 直接跳过（对 null/空白返回）。
- **旧版升级死锁**：v1.0.0.x 及更早的主程序传参未做转义（同样的引号陷阱），其自动更新必然失败，且崩溃发生在旧版 Updater 内——**旧版用户无法通过自动更新自愈，只能手动下载最新 zip 解压覆盖一次**。新版 Updater 的 `ResolveInstallDirectory` 会对带引号参数消毒（`Trim('"')`）并回退到自身所在目录兜底，但兜底只对新 Updater 生效。<｜end▁of▁thinking｜>

## 3. 发布与更新流程

### 3.1 发新版本（维护者操作）

```powershell
# 1. 修改 AssemblyInfo.cs 中的版本号（例如 1.0.0.2 → 1.1.0.0）
# 2. 运行打包脚本（自动完成：Release 构建 → 排除 pdb → 生成 zip → 计算 SHA-256 → 回写 update.xml）
.\pack-release.ps1 -RepoOwner <GitHub用户名> -Notes "1. xxx  2. xxx"
# 3. 在 GitHub 创建 Release：tag 填 v<版本号>（如 v1.1.0.0），附上 dist\Encodex-<版本号>.zip
# 4. 将脚本回写的 update.xml 提交到 main 分支（客户端读取的就是 main 上的这份）
```

产物位于 `dist/`（已 gitignore）：`Encodex-<版本>.zip`，文件位于 zip 根目录、不含 pdb。

### 3.2 首次发布前的一次性准备

1. `Services/AppUpdateService.cs` 中 `DefaultManifestUrl` 已指向 `AdonisZeng/Encodex` 仓库的 main 分支；
2. 运行 `pack-release.ps1 -RepoOwner AdonisZeng` 后，`update.xml` 中的下载链接会自动回写；
3. 仓库必须为 public（raw.githubusercontent.com 需要公开访问）。

### 3.3 客户端更新行为

- 入口：主界面右下角 🔄 按钮（`MainViewModel.CheckForUpdatesAsync`）；
- 比较规则：`update.xml` 的 `version` 大于本地程序集版本即提示更新；
- 失败处理：网络/解析/校验失败均以 `UpdateException` 的中文消息弹窗提示，不影响主功能；
- 下载显示进度百分比；下载完成并确认后应用才退出，避免误触导致转换中途中断。

## 4. 常用命令

```powershell
dotnet build Encodex.slnx -c Release          # 构建
dotnet test Test\Encodex.Tests.csproj -c Release   # 运行测试
.\pack-release.ps1 -RepoOwner <用户名> -Notes "<更新日志>"    # 打包发布
# CLI 无头转换（脚本/CI 集成；stdout 为 UTF-8，退出码 0=成功 1=有失败 2=参数错误）
.\bin\Release\net481\Encodex.exe --cli --src <文件夹> --target utf-8 [--out <目录> | --overwrite] [--ext .cs,.js]
```

## 5. 维护注意事项（踩坑记录）

- CLI 同步等待异步转换必须 `Task.Run(() => ConvertAsync(...)).GetAwaiter().GetResult()`：直接在 WPF 线程
  `GetResult()` 会因 DispatcherSynchronizationContext 死锁（单测线程无此上下文发现不了，须真实 exe 冒烟验证）。
- `net481` 限制：无 `System.Index`/`Range`（测试勿用 `list[^1]`）；无 `File.Move` overwrite 重载（改用
  `File.Replace` 做原子替换）、无 `Path.GetRelativePath`（用 `PathHelper`）、无 `Stream.ReadExactly`；
  `Encoding.GetEncoding("utf-16LE")` 等别名可用。
- 短文本（几字节到一两字）在任何统计检测器下都存在编码网格重叠的二义性（尤其 GBK 与 Big5 常用字重叠区）；本项目的多候选打分在
  常规中文短句/工程符号上已验证高准确率（见 `AntiMojibakeRegressionTests`），但仍鼓励用户在拿不准时用「预览选中文件」确认。
- 无 BOM 的 UTF-16/32 分支只在样本含 0x00 时进入，且要求零字节密度 ≥1%（≥4 个零字节），
  防止「普通文本里混入一两个 NUL」被当成 UTF-16 解码后静默改写；因此**完全不含 0x00 的纯中文
  UTF-16**（如全为 U+4E2D 且长段无换行）可能被判为二进制而跳过（不写入、不改源文件），属已知安全限制。
- 检测结果统一用对称编码名（`utf-16LE`/`utf-16BE`/`utf-32LE`/`utf-32BE`），转换端 `GetEncoding` 均能解析；
  `UnicodeEncoding(false).WebName` 是 `utf-16`（无 LE 后缀），勿用它做显示名。
- 更新器与更新服务属高危链路：改参数转义、路径穿越防护、SHA 校验、自替换回滚时必须保留/更新对应测试。
