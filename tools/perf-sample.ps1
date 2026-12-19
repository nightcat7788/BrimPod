# BrimPod 性能采样脚本：启动指定 exe，预热后按固定窗口多次采样 CPU / 内存 / 线程 / 句柄，输出一行 JSON。
# 用法：
#   powershell -ExecutionPolicy Bypass -File tools\perf-sample.ps1 -Exe <Island.App.exe 路径> [-Label new] [-Warmup 40] [-Samples 9] [-Window 10]
# 说明：
#   · 同一时刻只能跑一个 BrimPod（单实例互斥），脚本会先确认没有正在运行的实例；
#   · 两次对比必须用同一份 settings.json、同样的收起视图与相同的采样窗口，否则数字没有可比性；
#   · CpuMsPerSec = 每秒消耗的 CPU 毫秒（单核 1000 = 满载一个核），看均值也要看 min/max 判断噪声。
param(
    [Parameter(Mandatory = $true)][string]$Exe,
    [string]$Label = "run",
    [int]$Warmup = 40,
    [int]$Samples = 9,
    [int]$Window = 10
)

$ErrorActionPreference = 'Stop'
if (Get-Process -Name 'BrimPod', 'Island.App' -ErrorAction SilentlyContinue) {
    throw "已有 BrimPod 在运行，请先退出再采样（单实例互斥）"
}
if (-not (Test-Path -LiteralPath $Exe)) { throw "找不到 $Exe" }

$p = Start-Process -FilePath $Exe -WorkingDirectory (Split-Path $Exe -Parent) -PassThru
try {
    Start-Sleep -Seconds $Warmup
    $p.Refresh()
    $rates = @()
    for ($i = 0; $i -lt $Samples; $i++) {
        $c0 = $p.TotalProcessorTime
        Start-Sleep -Seconds $Window
        $p.Refresh()
        $rates += ($p.TotalProcessorTime - $c0).TotalMilliseconds / $Window
    }
    $stats = $rates | Measure-Object -Average -Minimum -Maximum
    [pscustomobject]@{
        Label       = $Label
        CpuMsPerSec = [math]::Round($stats.Average, 1)
        CpuMin      = [math]::Round($stats.Minimum, 1)
        CpuMax      = [math]::Round($stats.Maximum, 1)
        WorkingSetMB = [math]::Round($p.WorkingSet64 / 1MB, 1)
        PrivateMB   = [math]::Round($p.PrivateMemorySize64 / 1MB, 1)
        Threads     = $p.Threads.Count
        Handles     = $p.HandleCount
        Samples     = ($rates | ForEach-Object { [math]::Round($_, 1) }) -join ','
    } | ConvertTo-Json -Compress
}
finally {
    try { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } catch { }
    Start-Sleep -Seconds 2
}
