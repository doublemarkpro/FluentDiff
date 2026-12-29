# Shared compiler discovery for packaging and isolated runtime tests.
function Resolve-InnoCompiler([string] $Path) {
    if ($Path) {
        $compiler = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path)
        if ([IO.File]::Exists($compiler) -and [IO.Path]::GetFileName($compiler) -eq 'ISCC.exe') {
            return $compiler
        }
        throw "请用 -IsccPath 指定现有的 Inno Setup 7 或 6 编译器 ISCC.exe。当前路径为 $Path"
    }
    foreach ($major in 7, 6) {
        $uninstall = "Software\Microsoft\Windows\CurrentVersion\Uninstall\Inno Setup ${major}_is1"
        foreach ($key in "HKCU:\$uninstall", "HKLM:\$uninstall", "HKLM:\Software\WOW6432Node\$($uninstall.Substring(9))") {
            $installed = Get-ItemPropertyValue -LiteralPath $key -Name InstallLocation -ErrorAction SilentlyContinue
            if ($installed -and [IO.File]::Exists((Join-Path $installed 'ISCC.exe'))) {
                return Join-Path $installed 'ISCC.exe'
            }
        }
        foreach ($parent in ${env:ProgramFiles(x86)}, $env:ProgramFiles, "$env:LOCALAPPDATA\Programs") {
            if (-not $parent) { continue }
            $compiler = Join-Path $parent "Inno Setup $major\ISCC.exe"
            if ([IO.File]::Exists($compiler)) { return $compiler }
        }
    }
    throw '找不到 Inno Setup 7 或 6。请先安装，或用 -IsccPath 指定 ISCC.exe。仅生成常规发行包时可用 -SkipSetup。'
}

function Resolve-InnoMessages([string] $Compiler, [string] $CacheRoot) {
    $messages = Join-Path (Split-Path -Parent $Compiler) 'Languages\ChineseSimplified.isl'
    if ([IO.File]::Exists($messages)) { return $messages }
    # Inno 6 ships this translation separately.
    $messages = Join-Path $CacheRoot 'ChineseSimplified-6.7.4.isl'
    if (-not [IO.File]::Exists($messages)) {
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($messages))
        Invoke-WebRequest -Uri 'https://raw.githubusercontent.com/jrsoftware/issrc/is-6_7_4/Files/Languages/Unofficial/ChineseSimplified.isl' -OutFile $messages
    }
    if ((Get-FileHash -LiteralPath $messages -Algorithm SHA256).Hash -ne '7D544B9BB1D142CFA11F2E5D3CC8ABE2E55F8E066C5124E3772675AA236E1278') {
        throw '安装向导语言文件校验失败。'
    }
    return $messages
}
