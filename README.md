# FluentDiff

Windows x64 上的 WinUI 3 比较与合并工具。支持大文件分块核对、批量比较、命令行自动化、压缩包、Excel / CSV、JSON / XML、资源管理器右键比较、多标签会话、自定义规则与过滤器、三方合并、Git 冲突、目录双向同步、文本编辑、图片叠加、像素差异、二进制、HEX/BIN 按地址比较、MAP 内存分析和离线报告。

**[下载安装程序](https://github.com/doublemarkpro/FluentDiff/releases/latest/download/FluentDiff-Setup-x64.exe)**　·　[1.0.0 便携版](https://github.com/doublemarkpro/FluentDiff/releases/download/v1.0.0/FluentDiff-win-x64.zip)　·　[更新记录](https://github.com/doublemarkpro/FluentDiff/releases/latest)　·　[MIT 许可证](LICENSE)

[查看窄窗口布局](docs/screenshots/batch-narrow.png)　·　[开发与验收](docs/开发与验收.md)　·　[发布与更新](docs/发布.md)

## 1.0 正式版

![FluentDiff 1.0 比较首页](docs/screenshots/home.png)

在首页选择文件、文件夹、粘贴文本、三方比较或批量比较。拖入两个文件可直接开始，拖入三个文件可进入三方比较。想先试用时，点「打开示例」再双击 `Core/config.h`。按 **F1** 查看[快捷键](docs/screenshots/shortcuts.png)。

- **比较和定位**　优化重复行、长标识符和大文件批量统计，切换差异时复用右侧概览标记。目录按 F5 刷新后保留筛选、排序和所选路径。
- **编辑和保存**　查找无结果时停用当前块的定向复制。文件保存期间固定父目录，防止目标位置意外变化。Git 暂存保持对已核验内容的读取保护。
- **批量任务**　按路径筛选的目录任务跳过不匹配的普通文件。执行前可打开详情核对首列对齐。命令行会提前检查报告路径和格式。
- **布局**　统一图标与文字间距，校准文本表头和正文分隔线。同名文件缩短路径时优先显示不同的目录名。[查看窄窗口文本比较](docs/screenshots/text-narrow.png)

## 批量任务与自动化

### 批量比较

按 **Ctrl+B**，添加文件对或目录对，选择比较方式，按 **F5** 或 **Ctrl+Enter** 运行。双击完成的任务可以在新标签查看详情。缺失文件、读取失败、规则不适用会标为错误，后面的任务继续执行。

![批量比较结果](docs/screenshots/batch.png)

- **Ctrl+S** 保存任务清单，**Ctrl+E** 导出 HTML、CSV 或 JSON 汇总。报告请使用新的文件名。
- 运行 `FluentDiff.exe --batch-demo` 可直接查看 11 对示例。运行 `FluentDiff.exe --batch-ui .\Samples\Batch.json` 可先检查清单，再决定是否执行。
- 一份 UTF-8 JSON 清单最大 4 MiB、最多 1,000 对。相对路径以清单目录为准。任务按顺序执行，批量比较不会修改输入文件。

### 命令行与持续集成

在程序目录下运行。脚本可等待 `FluentDiff.Cli.exe` 结束，读取标准输出和退出码。单次比较的相对路径以当前工作目录为准。

```powershell
.\FluentDiff.Cli.exe --batch .\Samples\Batch.json --json
$LASTEXITCODE
.\FluentDiff.Cli.exe --compare old.bin new.bin --mode bytes --report result.html
.\FluentDiff.Cli.exe --compare old.csv new.csv --by-key --json
.\FluentDiff.Cli.exe --compare left right --mode folders --include "*.c;*.h" --exclude "build/"
.\FluentDiff.Cli.exe --help
```

| 退出码 | 含义 |
| --- | --- |
| `0` | 全部相同 |
| `1` | 至少一项有差异，且没有错误。随附示例的预期结果为 10 对不同、1 对相同 |
| `2` | 参数、比较或导出错误，优先于差异 |
| `130` | 通过 Ctrl+C 取消 |

`--json` 输出 UTF-8 JSON，`--report` 保存汇总。单次比较用 `--mode` 指定方式，批量任务在各自的 `mode` 字段设置。可选值为 `auto`、`bytes`、`text`、`folders`、`table`、`archive`、`json`、`xml`。默认自动识别目录、表格、压缩包、JSON 和 XML。普通文件默认逐字节核对。要忽略大小写或换行等差异，可使用 `--mode text --ignore-case --ignore-line-endings`。文本规则和专用格式受各自的解析上限约束。

清单的最小示例见下方。另有[完整清单](src/FluentDiff/Samples/Batch.json)。

```json
{
  "version": 1,
  "jobs": [
    { "left": "old.csv", "right": "new.csv", "mode": "table", "byKey": true },
    { "left": "old.c", "right": "new.c", "mode": "text", "rules": { "ignoreCase": true } }
  ]
}
```

### 大文件

普通文件超过 **32 MiB** 或文本超过 **50 万行** 时，桌面比较自动使用大文件视图，也可手动选择「大文件」。按相同偏移分块读取，支持取消、64 位十六进制定位和会话恢复。插入字节后，后续内容可能因偏移改变而连续显示为差异。

- **F7 / F8** 跳转差异，**Ctrl+D** 切换区间列表。扫描统计全部差异字节和连续区间，导航与明细报告保留前 10 万个区间。
- 十六进制每页读取 4 KiB。切换「文本片段」可在当前位置对照约 480 字节的上下文，按字符边界补齐。片段内行号与局部行对齐仅用于预览，统计始终按文件字节计算。
- 大文件视图只读。原有的表格、固件、图片等专用解析器保留各自上限。如只需验证文件内容一致，可手动指定 `bytes`。

| [十六进制定位](docs/screenshots/stream-hex.png) | [文本片段](docs/screenshots/stream-text.png) |
| --- | --- |
| ![十六进制偏移](docs/screenshots/stream-hex.png) | ![查看文本片段](docs/screenshots/stream-text.png) |

## 表格、压缩包与结构化数据

在首页点 **数据示例**，或运行 `FluentDiff.exe --documents`。五个标签分别打开 Excel、CSV、ZIP、JSON、XML 示例。使用自己的文件时可直接拖入两份文件。程序按扩展名选择视图，路径栏下拉菜单可切换到文本或二进制比较。

### Excel 与 CSV

![FluentDiff 表格比较与首列对齐](docs/screenshots/table.png)

- 支持 `.xlsx`、`.xlsm`、`.csv` 和 `.tsv`，无需安装 Excel。工作簿按工作表名称配对，默认按单元格地址对齐。与 CSV 或 TSV 混合比较时用第一张工作表的值对照文本表，其余工作表作为单侧内容列出。旧式 `.xls` 和 `.xlsb` 请先转换。
- 点「首列对齐」可消除行顺序变化的干扰。第 1 行用作表头，其余行的首列须为唯一、非空的单行键，最长 128 个字符。结果显示键、列和两侧实际地址。示例工作簿默认开启此选项及「仅看差异」。
- 比较原始值、单元格类型和公式文本。不会执行宏、重算公式或比较样式。日期等格式化数值可能显示为原始序列值。CSV 支持逗号、分号、制表符、引号内换行、UTF-8、GBK 及带 BOM 的 UTF-16。
- 每个输入最多 32 MiB、256 张工作表、10 万个单元格，文本总量最多 8,388,608 个字符。

### 压缩包

![固件压缩包差异](docs/screenshots/archive.png)

支持 ZIP、JAR、APK、TAR、TAR.GZ 与 TGZ。按区分大小写的相对路径配对，比较解压后的长度和完整 SHA-256，忽略打包时间与压缩方式。列表显示摘要前 8 位。可按顶层目录筛选，或按 Ctrl+R 设置包含和排除路径。选中两侧都有的文件，点「比较文本」在新标签中对照内容。不会在磁盘解包或回写压缩包。

每个压缩包最多 512 MiB、5 万个条目，单个文件解压后最多 256 MiB，合计最多 1 GiB。包内文本每侧最多 2 MiB。加密文件、链接、重复路径和不安全的相对路径会被拒绝。

### JSON 与 XML

| [JSON 节点](docs/screenshots/json.png) | [XML 节点](docs/screenshots/xml.png) |
| --- | --- |
| ![JSON 比较](docs/screenshots/json.png) | ![XML 比较](docs/screenshots/xml.png) |

JSON 按键路径和数组下标比较，区分数值、字符串、布尔和空值。忽略对象键顺序，拒绝重复键。XML 按命名空间、元素、属性和文本比较，保留子元素顺序，忽略属性顺序、排版缩进、注释和处理指令。禁用 DTD 和外部解析。每侧最多 8 MiB、64 层、10 万个节点。

这些视图都支持 **Ctrl+F** 查找路径或值、**Ctrl+D** 仅看差异、**F7 / F8** 导航和双击查看完整内容。保存会话会记住筛选范围和对齐方式。**Ctrl+E** 导出当前范围内的差异到 HTML 或 CSV。表格和结构化报告默认省略两侧值，仍会包含路径、工作表名或首列键，分享前请检查。

## 会话、规则与资源管理器集成

![FluentDiff 多标签比较会话](docs/screenshots/sessions.png)

**从资源管理器开始比较**　点首页「资源管理器右键菜单」并启用。右键第一个文件或文件夹，选择「FluentDiff · 选为左侧」，再右键同类的另一项，选择「FluentDiff · 与已选项比较」。Windows 11 用户可从「显示更多选项」进入。左侧选择可重复使用 24 小时。菜单按当前用户注册，默认关闭。更换便携版目录后，可在新副本中重新启用。删除便携版前请先禁用菜单。

**保存和恢复比较会话**　Ctrl+Alt+S 保存当前窗口中可恢复的标签，Ctrl+O 打开会话管理。可选择命名保存，或另存为新的 `.fluentdiff` 文件。把会话文件拖到首页，或使用 `FluentDiff.exe --session "项目.fluentdiff"` 打开。检查来源、路径及仓库后再确认恢复。导出文件包含绝对路径和规则，请谨慎分享。

- 保存标签顺序、活动标签、比较方式、规则快照、目录筛选和排序、文本编码和差异位置、固件基址、MAP 分组、图片叠加比例与容差。
- 恢复时重新读取磁盘。同步预览回到目录比较，三方比较只恢复输入，Git 冲突重新读取索引。不会重复执行同步、覆盖文件或暂存更改。未保存的文本、粘贴内容、临时示例和合并选择不会写入会话。
- 可在会话管理中启用「退出时记住可恢复的比较」。下次启动后按 Ctrl+O，选择「上次退出」并点「恢复会话」。关闭该选项会清除自动记录。每次最多保存 20 个标签，本机可保存 40 个命名会话和 40 个自定义规则组。
- 会话和规则位于 `%LOCALAPPDATA%\FluentDiff\workspace.json`。删除本机规则组不影响已保存的会话快照。

**比较规则与过滤器**　按 Ctrl+R，在精确比较、跨平台文本、嵌入式源码、文档和日志之间切换。也可填写规则名称，点「保存并应用」。

![自定义文本比较和目录过滤](docs/screenshots/rules.png)

| 设置 | 用法 |
| --- | --- |
| 文本比较 | 可忽略大小写、行内空白、行尾空白及换行符差异。只对双栏文本生效，保留文件原文 |
| 忽略正则 | 逐行忽略匹配片段，例如 `build=\d+`。最多 512 字符，使用非回溯模式，不支持前后查找和反向引用 |
| 包含 | `*.c;*.h;src/**/*.cpp` 只显示匹配文件及必要的上级目录。留空包含全部 |
| 排除 | `.git/;build/;**/generated/;*.bak` 隐藏匹配的目录树和文件。排除优先 |

路径规则不区分大小写。无斜杠时匹配任意层级的名称，含斜杠时按相对路径匹配。用 `./` 限定根目录，`?` 代表单个字符，`*` 匹配单段，`**/` 跨零层或多层。每栏最多 128 项，使用分号分隔。

目录仍按字节核验，双击进入文本后应用文本规则。路径过滤会影响同步预览的范围。启用路径过滤后，目录报告默认只导出可见项目。

## 三方合并与 Git

![FluentDiff 三方比较与冲突解决](docs/screenshots/three.png)

在首页点「三方示例」体验一次固件配置合并。使用自己的文件时，点「三方比较」或拖入三份文件，核对基准、本地和传入版本。上方三栏按**本地、基准、传入**排列，下方显示选中区块的合并结果。

1. 独立修改和双方相同的改动自动合并。用 F7 / F8 定位尚未解决的冲突，也可以点任意差异行重新选择。
2. 采用本地、基准、传入，或在「保留双方」中指定顺序。「手动编辑」默认从本地内容开始，按 Ctrl+Enter 应用。Ctrl+Z / Y 可撤销和重做选择。
3. 点击「完整预览」检查全文。未解决时显示临时冲突标记，解决后才可按 Ctrl+S 保存。三个输入保持只读，默认另存为 UTF-8 新文件。覆盖已指定的输出时保留原编码及同目录备份。

**从仓库打开**　安装 Git for Windows 后，点「Git 冲突」，选择受信任的工作树。程序读取 Git 索引的阶段 1、2、3，支持双方修改和双方新增。无共同祖先时使用空基准。Git 模式每个版本及冲突列表上限为 4 MiB。删除冲突、链接、子模块和二进制请在 Git 中处理。保存会替换工作树中该文件的内容，包括在其他编辑器里已做的部分解决。确认「暂存解决结果」后才会执行该文件的 `git add`，不会提交或推送。

**从 Git 调用**　参阅 [Git 工具配置](docs/Git.md)。使用 `--mergetool` 时，确认保存后自动退出并返回 0，由调用方 Git 负责暂存。关闭或取消返回非零。

## 启动与比较

目标为 Windows 10 2004（内部版本 19041）及以上的 x64 系统。普通比较和三方文件合并可离线使用，无须安装 Git。

| 版本 | 适用情况 |
| --- | --- |
| [安装版](https://github.com/doublemarkpro/FluentDiff/releases/latest) | 推荐。按当前用户安装，缺少运行库时先列出明细，确认后从 Microsoft 下载 |
| [便携版](https://github.com/doublemarkpro/FluentDiff/releases/download/v1.0.0/FluentDiff-win-x64.zip) | 自带 .NET 和 Windows App Runtime。完整解压到独立目录，运行 `FluentDiff.exe` |
| [轻量版](https://github.com/doublemarkpro/FluentDiff/releases/download/v1.0.0/FluentDiff-lite-x64.zip) | 已安装 x64 .NET Runtime 11.0.1 或同系列更新补丁、Windows App Runtime 2.7 和 VC++ 运行库 |

点标题栏右上角的「检查更新」，从 GitHub Releases 读取签名清单。确认更新后优先使用适用的差分包，也支持回退至完整包。安装前会检查未保存的编辑、同步选择和同目录其他实例。更新保留现有示例文件。

| 安装向导 | 应用内更新 |
| --- | --- |
| ![浅色安装向导](docs/screenshots/setup.png) | ![0.9.0 至 1.0.0 增量更新](docs/screenshots/upgrade10-offer.png) |
| [深色界面](docs/screenshots/setup-dark.png) | [重启完成](docs/screenshots/upgrade08-complete.png) · [升级实测](docs/发布.md) |

把两项一起拖进窗口，或分别将它们拖到左、右两侧。也可以点「选择文件」或「选择文件夹」，或在顶部填好两条路径后按 Enter。临时核对两段代码时，点「粘贴文本」，填入两侧内容，按 Ctrl+Enter。

也可以在程序目录打开 PowerShell，任选一条命令启动。比较自己的文件时，把示例路径换成实际路径。

```powershell
.\FluentDiff.exe --sample
.\FluentDiff.exe --engineering
.\FluentDiff.exe --documents
.\FluentDiff.exe --images
.\FluentDiff.exe --merge
.\FluentDiff.exe --sync
.\FluentDiff.exe --three-demo
.\FluentDiff.exe --three base.h local.h incoming.h merged.h
.\FluentDiff.exe --git . src/config.h
.\FluentDiff.exe "D:\工程\旧版" "D:\工程\新版"
.\FluentDiff.exe "D:\工程\旧版\config.h" "D:\工程\新版\config.h"
```

## 目录同步

点首页「同步示例」或用 `--sync` 启动。程序会在系统临时目录的 `FluentDiff\Sync-…` 中创建两个独立的 Sensor 工程副本。初始计划有 8 项复制、3 个冲突，另有 1 个相同文件。可以放心试用，不会改动随包工程。

![同步清单，左、右复制方向与待处理冲突](docs/screenshots/sync.png)

1. **预览范围。** 比较两个目录后，点右上角「同步预览」或按 Ctrl+S。范围是当前列表所有页，受路径规则、搜索、状态筛选、折叠及隐藏中间文件影响。也可以选中一行，在底部只预览该文件的复制、删除或选中目录中的可见内容。
2. **选择策略。** 默认「双向同步」。首次只在一侧发现的文件建议复制到另一侧。同名内容不同时需要选择方向。成功同步后，按上次共同版本判断改动，单侧修改建议更新另一侧，双方修改或单侧删除则提示冲突。「左到右」和「右到左」按指定方向新增或覆盖，保留仅在目标侧存在的文件。「手动选择」从全部跳过开始。
3. **处理冲突。** F7 / F8 在待处理项间移动。「查看差异」在新标签中打开两侧文件，可先编辑保存，再回到预览按 F5 重新核验。选中行后，用 Alt+← / → 指定复制方向，或点「跳过」。删除必须手动选择具体一侧。切换模式会重置计划。刷新只重新核对原范围内仍可见的项目。
4. **核对后执行。** 预览页的「变更」「冲突」「到左侧」「到右侧」「删除」「全部」只筛选显示。**执行会处理整份计划**。还有冲突时不能执行。点「执行同步」或按 Ctrl+Enter，核对左右根目录和完整清单后点「确认执行」。程序先复核整批，再逐项执行。途中可以停止，已完成的操作会保留。返回目录会重新核验。

### 备份与限制

- 覆盖或删除前会先备份并核对原文。结果页可打开备份目录。备份位于 `%LOCALAPPDATA%\FluentDiff\SyncBackups\批次\Left` 或 `Right` 下，保留原相对路径。删除不经过回收站。需要恢复时，将对应备份复制回原位置。备份不会自动清理。
- 共同版本记录在 `%LOCALAPPDATA%\FluentDiff\SyncState`，使用目录对、相对路径及文件内容的哈希和删除标记，不含原文。清除记录会影响单侧删除识别。仅预览、取消确认不会写入比较目录或建立共同版本。
- 支持嵌套路径和空目录创建。**不自动传播删除，不递归删除目录**。遇到同名文件与目录、大小写冲突、只读文件、硬链接、重解析点或无权限项目时会排除或中止。识别出的敏感文件、版本管理元数据和 `.bak` 备份默认排除。目录不能相同、互相嵌套或与同步数据目录重叠。
- 同步核对文件身份、修改时间、长度及内容。新建副本和备份使用当前账户权限。复制普通文件时保留修改时间，不承诺完整复制访问控制、附加数据流或其他文件系统元数据。执行期间请避免其他程序重命名或改写目标。中途失败时按结果页核对已完成的项目和备份，再重新预览。

## 编辑与双向合并

在首页点「合并示例」，或用 `--merge` 启动。程序在系统临时目录的 `FluentDiff\Merge-…` 下新建两份配置文件副本。左侧是 GBK，右侧是 UTF-8。可以试着合并和保存，随包示例会保留原样。要长期保存，请选「另存为…」并指定自己的目录。

![选中配置文件的一处差异，底部可向左或向右复制](docs/screenshots/merge.png)

1. **选中差异块。** 单击有变化的行，或按 F7 / F8 定位。底部显示左右行号。「复制到右侧」把当前块的左侧内容写入右侧草稿，「复制到左侧」方向相反。源侧为空会删除目标行。右下角带剪贴板图标的「复制左侧」「复制右侧」仅复制原文。
2. **合并多处。** 「全部到左侧 / 右侧」一次合并当前比较规则下的全部差异块，撤销一次即可还原。被忽略的相同行仍沿用目标文本。复制的块保留来源换行符，必要时补齐末行分隔。
3. **手动编辑。** 点任一侧的「编辑」或双击对应行，另一侧供对照。按 Ctrl+Enter 应用并重新比较。手动编辑时未改行保留原换行，新行和改动行使用该侧常用换行符。点「取消编辑」可放弃本轮输入。
4. **撤销和重做。** 比较页按 Ctrl+Z / Ctrl+Y，按操作顺序跨两侧回退或重做。历史最多保留 200 步、128 MiB 的文本片段，交换左右或切换忽略规则后仍可用。编辑器内的快捷键只作用于本轮输入。
5. **确认保存。** 圆点表示当前侧有修改。按 Ctrl+S 或点对应侧「保存」，核对路径后确认。两侧均已改动时，逐侧保存。保存后仍能撤销，需再次确认保存才会改动磁盘。返回、刷新或关闭时会提醒未保存的编辑。

保存原文件时会核对文件标识、元数据和原始字节。按原编码与 BOM 设置严格写入同目录临时文件，完成替换后在原目录保留一份独立的 `.bak` 备份。请妥善保管备份中的原文。若目标已被外部修改或原编码不能表示新字符，请再次点「保存」并选择「另存为…」。另存、粘贴文本首次保存、单侧缺失时均使用 UTF-8 无 BOM 新建文件。只读、硬链接或左右指向同一文件时只能另存，路径含重解析点时无法写入。

## 图片比较

在首页点「图片示例」或用 `--images` 启动。随附的两张电路板图尺寸为 1100 × 760，版本标记、TX 指示灯、跳线和电阻有变化。容差为零时共 11,608 个差异像素，分成 4 个区域。

![并排查看两版电路板，红框标出变化](docs/screenshots/images.png)

拖入两张图片会自动打开图片视图。从目录比较双击相应的文件也可以进入。用滚轮缩放、按住左键拖动平移，双击切换适应窗口和实际大小。指针所在的原图坐标和左右 RGBA 十六进制值显示在底部。

| 视图 | 操作与判读 |
| --- | --- |
| 并排 | 两侧同步缩放和平移。勾选「标出差异」显示区域外框。点击区域或用 F7 / F8 定位 |
| [叠加](docs/screenshots/overlay.png) | 在左上角对齐，以预乘透明度混合。拖动「右图占比」，0% 显示左图，100% 显示右图 |
| [像素差异](docs/screenshots/pixel.png) | 橙红标出超出容差的像素，青色表示只有一张图覆盖该处。拖动「通道容差」重新计算 |

按原始尺寸解码，应用 EXIF 方向与 sRGB 色彩管理。以 8 位 RGBA 通道为单位，只要有一个通道的绝对差值大于容差，就计为变化。两侧完全透明时忽略隐藏的 RGB。仅一边有数据的像素始终算差异，统计总数取两个图像矩形的并集。相邻网格合并为最多 512 个导航区域，像素数逐点计算。缩放、平移、叠加比例不影响统计。

支持 PNG、JPEG、BMP、GIF、TIFF、ICO 等系统可解码的格式，WebP、HEIF、AVIF 等依赖本机编解码器。多帧文件仅处理首帧。系统无法解码某一侧时，另一侧仍能预览，可切换到「二进制」查看文件内容。

## 外部工具

在文件或目录比较中点右上角「外部工具」，也可按 Ctrl+T。选择「配置外部工具…」可分别指定编辑器和比较器。自动检测记事本、Notepad++、VS Code、WinMerge、Beyond Compare 和 KDiff3 的常见安装位置。未找到时可直接浏览到本机程序。

- 文件可以单独打开左侧或右侧，也可以把两个文件交给比较器。目录视图支持当前两个目录或选中行。粘贴文本不会写入临时文件或提供给外部工具。
- 自定义编辑器接收一个路径，比较器按左、右顺序接收两个路径。VS Code 只比较文件。路径作为独立参数传递，设置中只填写程序文件路径。
- 只有点击菜单命令才启动工具。**外部工具会得到原始路径，可以修改文件**。返回 FluentDiff 后按 F5 重新比较。配置保存在 `%LOCALAPPDATA%\FluentDiff\external-tools.json`，独立于 FluentGit。

## 用示例核对一次改动

在首页点「打开示例」或用 `--sample` 启动，程序会读取随附的 `Sensor_v1.8` 和 `Sensor_v1.9`。**示例仅用于比较，不能烧录到设备。**

1. 等目录核验完成，点「不同」，在「筛选路径」中输入 `Core`。两侧的 `main.c` 都是 200 字节，但 ADC 初始化方式有变化。
2. 双击 `Core/config.h`，左侧为 GBK，右侧为 UTF-8。按 F8 逐块核对采样参数、DMA、超时和行尾空格。
3. 点「忽略行尾空白」，差异从 4 块减少到 3 块。按 Esc 返回目录，文件仍标为「不同」。

![示例工程的双栏目录与比较结果](docs/screenshots/folders.png)

点击列头可按名称、大小或修改日期为两侧同步排序。按住 Ctrl 可组合多个状态筛选。选中文件后按 Ctrl+Enter，可以在独立标签中打开两侧均存在的文件。右上角齿轮可设置配色和行高，[查看深色海风预览](docs/screenshots/appearance.png)。

## 如何读懂结果

**目录按原始字节核验。** 文件长度不同即可判定不同，等长文件按块读取比较。仅左、仅右表示文件只存在于一侧。待核验、异常和跳过的项目都不能判作相同。程序默认不跟随重解析点。识别到 Keil、IAR、STM32Cube 等工程时，取消「隐藏中间文件」可查看目标文件和依赖文件。

**文本按两侧编码分别解读。** 优先识别 BOM，无 BOM 时先检查 UTF-8，再尝试 GBK。可点两侧的编码按钮，为无 BOM 的 UTF-16 文件选择 LE 或 BE。忽略换行符和行尾空白只影响文本结果。选中差异块后，点「复制左侧」或「复制右侧」可取得该侧原文。

![配置文件的双栏文本、行号和词级差异](docs/screenshots/text.png)

## 二进制、固件和 MAP

在首页点「工程示例」，或用 `--engineering` 启动，即可在三个标签中查看两版 Sensor 的 BIN、HEX 和 MAP。也可以直接拖入自己的文件，或从目录中双击一对文件。路径栏右侧的下拉菜单可以切换比较方式。

**二进制** 按文件偏移对齐。成对 BIN 默认使用此模式，逐字节显示十六进制数据，空间足够时同时显示 ASCII。F7 和 F8 在连续差异区间间移动。「仅看差异」保留含变化的行。地址框接受 1 至 8 位十六进制数，可以带 `0x` 前缀。按 Enter 定位。

![原始二进制与 ASCII](docs/screenshots/binary.png)

**固件地址** 按 32 位地址比较 Intel HEX 与 BIN。两份 BIN 也能手动切换到此模式。为左右侧分别设置 BIN 起始基址或 HEX 地址增量，再点「应用偏移」。空洞显示为 `--`，与值为 FF 的字节分开。两侧都没有数据的整行会跳过。入口地址单独提示，差异字节数只统计映像数据。

- 对比两个版本的 Sensor.hex，3 个差异字节位于 0x08001240–0x08001241 和 0x08001A0A。
- 用同一版本 Release 目录的 Sensor.hex 对比 Sensor.bin。让 HEX 增量保持为零，BIN 基址填 0x08001230。此时原始文件不同，映像数据相同。

![按地址比较 HEX 和 BIN](docs/screenshots/mixed.png)

**MAP 分析** 支持 Keil、IAR、IAR XLINK（MSP430）和 GNU ld 的常见链接输出。上方显示 Flash 与 RAM 用量，下面按函数、模块、段、变量分组，按变化绝对值从大到小排列。变化量为右侧减左侧。缺少完整尺寸表、容量或汇总时显示不可用。链接结果只反映静态用量，无法据此判断运行时峰值。

![Sensor 工程 MAP 内存比较](docs/screenshots/map.png)

## 本地报告

点「导出报告」或按 Ctrl+E，选择离线 HTML 或 UTF-8 CSV。路径留空会打开保存窗口，直接填完整路径则只新建文件。报告不能覆盖输入文件，在目录会话中需保存在比较目录之外。

- 目录报告只附相对路径、大小和状态，跳过已识别的敏感项。启用路径过滤时默认只导出当前列表，其他情况默认导出完整扫描结果，均可手动切换范围。
- 文本报告默认只附规则、行号和统计。勾选「附上差异行原文」后会包含源代码或粘贴的文本。已应用但未保存的内容会参与报告，报告中注明未保存状态。
- 二进制和固件报告列出完整统计和前 1,000 个差异区间，超过上限时注明截断。报告不附原始字节。
- 图片报告包含尺寸、容差、变化比例、区域坐标、尺寸和像素数，不嵌入原图。
- MAP 报告含内存汇总与符号名称，可选择全部分组或当前分组，不受名称搜索限制。分享前请检查相对路径、符号和原文。

## 预览限制

- 图片每侧文件最多 **64 MiB**。单张图片和左上对齐后的外接矩形均最多 **16,777,216 像素**。原图超限时可改用文件字节比较。

- 完整文本对齐每侧最多 **32 MiB、50 万行**，单行最多显示前 8192 个字符。大量改动超出计算预算时，部分段落会粗略对齐。
- 任一侧超过 4,194,304 个 UTF-16 代码单元时，禁用全文编辑，仍可按块合并。保存结果按实际编码计算，上限为 32 MiB。会话关闭后不恢复撤销历史。
- 列表每页最多显示 1,000 行。超过一页时可用底栏按钮翻页。差异跳转和查找跨页生效。
- 常规二进制视图和固件比较每侧最多 **32 MiB**，更大的原始文件可用大文件视图，MAP 每侧最多 **64 MiB**。Intel HEX 最多支持 262,144 个离散数据段，校验和错误、记录重叠和地址溢出会提示出错。
- 自动模式会为可读取的成对二进制文件打开完整比较。超过上限的普通文件、单侧二进制或手动文本解码失败时可使用前 **4096 字节**预览。目录按字节判等不受预览上限限制。

## 常用快捷键

| 操作 | 快捷键 |
| --- | --- |
| 新建、切换、关闭比较 | Ctrl+N、Ctrl+Tab、Ctrl+W |
| 目录同步预览、核对同步计划 | Ctrl+S、Ctrl+Enter |
| 预览中指定复制方向、前后冲突 | Alt+← / →、F7 / F8 |
| 筛选路径、名称、查找文本或定位地址 | Ctrl+F |
| 导出差异报告 | Ctrl+E |
| 外部工具 | Ctrl+T |
| 图片适应窗口、实际大小 | Ctrl+0、Ctrl+1 |
| 图片缩放 | Ctrl 加加号或减号、滚轮 |
| 上一处、下一处差异 | F7、F8 |
| 当前差异块复制到左侧、右侧 | Alt+←、Alt+→ |
| 应用本轮编辑、比较粘贴文本 | Ctrl+Enter |
| 保存、撤销、重做 | Ctrl+S、Ctrl+Z、Ctrl+Y |
| 上一页、下一页 | Ctrl+PageUp、Ctrl+PageDown |
| 切换左右路径或文本输入框 | F6 |
| 第一处、最后一处差异 | Alt+Home、Alt+End |
| 仅看差异，图片切换并排与像素差异 | Ctrl+D |
| 交换左右、重新比较 | Ctrl+Shift+S、F5 |
| 关闭查找或返回 | Esc |
| 帮助、个性化 | F1、Ctrl+, |

首页的「记住最近比较的路径」默认关闭。启用后，路径记录保存在 `%LOCALAPPDATA%\FluentDiff\recent.json`。取消勾选可清除记录。粘贴文本仅在主动保存或导出时写入文件。

## 从源码构建

安装 .NET 11 SDK 和 Git for Windows 后，在仓库根目录用 PowerShell 7 运行 `.\build.ps1`。脚本还原、编译并运行核心测试，在 `artifacts` 下生成依赖运行库的开发包 `FluentDiff-1.0.0-win-x64.zip` 和 SHA-256 校验文件。单独测试可运行 `dotnet run --project tests\FluentDiff.Tests`、`dotnet run --project tests\Updater`。制作安装程序和双版本更新包见 [发布指南](docs/发布.md)。

桌面回归可在 Windows PowerShell 5.1 中运行以下命令。脚本会启动独立窗口，使用 UI Automation 校验交互，结束后关闭测试实例。

```powershell
$exe = Resolve-Path .\artifacts\FluentDiff-1.0.0-win-x64\FluentDiff.exe
.\tests\FluentDiff.UI.Tests\Smoke.ps1 -Exe $exe -Extended
.\tests\FluentDiff.UI.Tests\Layout.ps1 -Exe $exe
.\tests\FluentDiff.UI.Tests\Batch.ps1 -Exe $exe
.\tests\FluentDiff.UI.Tests\Stream.ps1 -Exe $exe
.\tests\FluentDiff.UI.Tests\CommandLine.ps1 -Exe $exe
.\tests\FluentDiff.UI.Tests\LargeFiles.ps1 -Exe $exe
.\tests\FluentDiff.UI.Tests\Engineering.ps1 -Exe $exe
.\tests\FluentDiff.UI.Tests\Images.ps1 -Exe $exe
.\tests\FluentDiff.UI.Tests\Merge.ps1 -Exe $exe
.\tests\FluentDiff.UI.Tests\Sync.ps1 -Exe $exe
.\tests\FluentDiff.UI.Tests\Three.ps1 -Exe $exe
.\tests\FluentDiff.UI.Tests\Three.ps1 -Exe $exe -GitToolOnly
.\tests\FluentDiff.UI.Tests\Workspace.ps1 -Exe $exe
.\tests\FluentDiff.UI.Tests\Restore.ps1 -Exe $exe
.\tests\FluentDiff.UI.Tests\Documents.ps1 -Exe $exe
```

[产品与界面](docs/产品与界面.md) · [开发与验收](docs/开发与验收.md) · [离线原型](docs/prototype/index.html) 仅供设计参考，含尚未实现的功能。
