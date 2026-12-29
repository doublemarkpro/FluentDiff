# FluentDiff 与 Git

## 打开索引冲突

在首页点「Git 冲突」，选择受信任的仓库目录和一个未合并文件。也可以在仓库根目录运行以下命令，把程序路径替换为实际安装位置。

```powershell
& "$env:LOCALAPPDATA\Programs\FluentDiff\FluentDiff.exe" --git .
& "$env:LOCALAPPDATA\Programs\FluentDiff\FluentDiff.exe" --git . src/config.h
```

| 栏位 | 索引阶段 | 含义 |
| --- | --- | --- |
| 本地 | 2 | ours |
| 基准 | 1 | 共同祖先。双方新增时为空 |
| 传入 | 3 | theirs |

变基期间，ours 通常是已重放到的上游历史，theirs 是正在重放的提交。请按标题中的对象编号核对版本。FluentDiff 读取索引中的原始文本，不解释工作区的冲突标记。先前在其他编辑器中做的部分解决不会自动加入预览。保存覆盖工作区前会提示确认并保留备份。

程序仅在点击「暂存解决结果」并确认后运行 `git add -- <文件>`。请先检查仓库配置和属性，暂存可能触发 Git 过滤器。程序不创建提交。文件或索引在加载之后发生变化时，请重开冲突核对。未合并的删除、符号链接、子模块、二进制或使用特殊转换规则的文件建议直接通过 Git 处理。

## 配合 git mergetool 与 git difftool

下面的命令只配置当前仓库。先在 **PowerShell 7.3 或更新版本**中进入该仓库。如果使用便携版，请先将第一行改为实际 exe 路径。

```powershell
$exe = (Resolve-Path "$env:LOCALAPPDATA\Programs\FluentDiff\FluentDiff.exe").Path.Replace('\','/')
$merge = '"{0}" --mergetool "$BASE" "$LOCAL" "$REMOTE" "$MERGED"' -f $exe
$diff  = '"{0}" --difftool "$LOCAL" "$REMOTE"' -f $exe
git config --local mergetool.fluentdiff.cmd $merge
git config --local mergetool.fluentdiff.trustExitCode true
git config --local difftool.fluentdiff.cmd $diff

git mergetool --tool=fluentdiff --no-prompt -- src/config.h
git difftool --tool=fluentdiff --no-prompt -- src/config.h
```

Git Bash 也可以直接写入命令。将示例中的路径替换为实际路径。保留内部双引号以支持带空格的文件名。

```bash
git config --local mergetool.fluentdiff.cmd '"D:/Apps/FluentDiff/FluentDiff.exe" --mergetool "$BASE" "$LOCAL" "$REMOTE" "$MERGED"'
git config --local mergetool.fluentdiff.trustExitCode true
git config --local difftool.fluentdiff.cmd '"D:/Apps/FluentDiff/FluentDiff.exe" --difftool "$LOCAL" "$REMOTE"'
```

`--mergetool` 以独立窗口打开。解决所有冲突，点击「保存结果」并确认后返回 0，Git 接手暂存。取消或关闭返回非零，保留原始文件与冲突索引。Git 可能另外保留 `.orig` 备份。

`--difftool` 打开普通双栏比较。Git 提供的临时文件在窗口关闭后可能被清理。仅需查看时请勿编辑或保存。

## 不使用 Git 的三方比较

```powershell
.\FluentDiff.exe --three base.txt local.txt incoming.txt
.\FluentDiff.exe --three base.txt local.txt incoming.txt merged.txt
```

未指定第四个路径时，保存会要求选择新文件。结果路径不能与任一输入指向同一文件。单份输入上限 32 MiB、50 万行。程序按行对齐，统一处理 CRLF、LF 与 CR 的对比。超大差异可能按整段呈现。手动编辑每块最多 1,048,576 个字符，完整预览超过该长度会提示截断。
