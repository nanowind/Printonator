# test_full.ps1 — Build + test TOÀN BỘ repo, ghi log đầy đủ (tools/test_full.log) + phản chiếu console.
#
# Cách dùng (non-interactive — chạy được từ CI/agent, KHÔNG prompt):
#   pwsh tools/test_full.ps1                    # build + test
#   pwsh tools/test_full.ps1 -SkipBuild         # chỉ test (--no-build)
#   pwsh tools/test_full.ps1 -SkipBuild -IncludeDesktopUi   # + 5 test FlaUI (mở app thật, chiếm focus/chuột/clipboard)
#
# Mặc định 5 test FlaUI (DesktopFact) bị SKIP. Chỉ chạy khi có -IncludeDesktopUi
# (script đặt PRINTONATOR_UI_TESTS=1 cho tiến trình dotnet test con).
#
# Pattern bắt buộc của repo: `dotnet test` TRỰC TIẾP treo ở pha build trên máy này
# → luôn chạy `dotnet build` trước rồi `dotnet test --no-build`.
#
# Log: GHI ĐÈ mỗi lần chạy (header ghi rõ lệnh + thời gian + working dir).
# Cleanup (finally + trap): kill CHỈ các process do test/app này spawn (testhost, vstest.console,
# Printonator.UI) — TRỪ một `Printonator.UI` đã chạy từ trước khi script bắt đầu (app của user).
# TUYỆT ĐỐI KHÔNG đụng chrome/msedge/trình duyệt của user.

param(
    [switch]$SkipBuild,
    [switch]$IncludeDesktopUi,   # bật 5 test FlaUI (mở app thật, chiếm focus/chuột)
    # Watchdog: mỗi giai đoạn test (Core / UI theo project) bị giới hạn thời gian; quá
    # ngưỡng → coi là HUNG, tree-kill cả subtree dotnet test (testhost/app UI) để KHÔNG
    # để process mồ côi + không block mãi. Lý do: test UI (FlaUI launch app) từng treo
    # vĩnh viễn trên máy này — không watchdog = vstest không trả, finally cleanup chạy
    # không kịp, script block mãi + rải mồ côi (đúng lỗi vừa gặp).
    [int]$TestTimeoutSec = 300
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot          # = thư mục repo (chứa Printonator.sln)
$logFile = Join-Path $PSScriptRoot "test_full.log"

$script:cleaned = $false

# ===== Header log: lệnh đầy đủ + thời gian + working dir =====
$runLine = if ($SkipBuild) { 'dotnet test Printonator.sln --no-build' } else { 'dotnet build Printonator.sln + dotnet test Printonator.sln --no-build' }
if ($IncludeDesktopUi) { $runLine += '  [desktop UI]' }
$header = @"
==============================================================
RUN   $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')  (user: $([Environment]::UserName))
Cmd:  $runLine
Workdir: $root
Log:  $logFile  (ghi đè mỗi lần chạy)
==============================================================
"@
Set-Content -Path $logFile -Value $header -Encoding utf8
Write-Output $header

# ===== Cleanup: đóng process do TEST spawn (không đụng app của user) =====
# CHỈ `Printonator.UI` mới là thứ user tự mở → chụp PID của nó TRƯỚC khi test chạy và giữ lại.
# Các tên dotnet-test (testhost/vstest.console) KHÔNG snapshot: testhost sót từ lần chạy hỏng
# phải bị dọn mỗi lần, không thì nó khoá file build của lần sau.
$script:sweepNames = @('testhost', 'testhost.x86', 'testhost64', 'vstest.console', 'Printonator.UI')
$script:preexistingIds = @{}
foreach ($p in @(Get-Process -Name 'Printonator.UI' -ErrorAction SilentlyContinue)) {
    $script:preexistingIds[$p.Id] = $true
}

function Cleanup-Processes {
    if ($script:cleaned) { return }
    $script:cleaned = $true
    # Chỉ tên process thuộc hệ sinh thái dotnet test + app này; testhost.x86/testhost64 là
    # biến thể cùng họ (dotnet test) — KHÔNG có name nào là chrome/msedge/browser của user.
    $killed = @(); $kept = @()
    foreach ($name in $script:sweepNames) {
        foreach ($p in @(Get-Process -Name $name -ErrorAction SilentlyContinue)) {
            if ($script:preexistingIds.ContainsKey($p.Id)) { $kept += "$name($($p.Id))"; continue }
            Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
            $killed += "$name($($p.Id))"
        }
    }
    $msg = if ($killed.Count -gt 0) { "cleaned: killed $($killed -join ', ')" }
           elseif ($kept.Count -gt 0) { "cleaned: kept (process của user) $($kept -join ', ')" }
           else                     { 'cleaned: no leftover testhost/vstest.console/Printonator.UI' }
    if ($killed.Count -gt 0 -and $kept.Count -gt 0) { $msg += "  (giữ process của user: $($kept -join ', '))" }
    $msg | Tee-Object -FilePath $logFile -Append
}

# Log 1 dòng ra cả file lẫn console
function Log([string]$text) { $text | Tee-Object -FilePath $logFile -Append }

# Chạy lệnh, ghi toàn bộ output, trả về array dòng (string hóa để log sạch).
# KHÔNG dùng `& $cmdArgList` với array: PS 5.1 nối array thành 1 chuỗi rồi coi
# cả chuỗi là tên lệnh ("The term 'dotnet build ...' is not recognized").
# → tách exe + args, splat args: & $exe @args2 (params = positional args).
function Invoke-Logged([string[]]$cmdArgList) {
    $exe = $cmdArgList[0]
    $args2 = @($cmdArgList | Select-Object -Skip 1)
    $raw = @(& $exe @args2 2>&1)
    $lines = $raw | ForEach-Object { $_.ToString() }
    $lines | Tee-Object -FilePath $logFile -Append   # input vào tail: tự in ra console
    return ,$lines
}

try {
    trap {
        Log "`n[FATAL] $($_.Exception.Message)"
        exit 1
    }

    # ===== 1) Build =====
    if (-not $SkipBuild) {
        Log "`n==== [1/2] dotnet build Printonator.sln ===="
        $buildOut = @(Invoke-Logged @('dotnet', 'build', 'Printonator.sln'))
        $buildCode = $LASTEXITCODE
        if ($buildCode -ne 0) {
            Log "`nBUILD FAILED (exit $buildCode) — KHÔNG chạy test (--no-build sẽ fail/mơ hồ)."
            exit $buildCode
        }
        Log "`nBUILD OK."
    }
    else {
        Log "`n==== [SkipBuild] Bỏ qua dotnet build — chỉ chạy dotnet test --no-build. ===="
    }

    # ===== 2) Test — MỖI project một lần chạy TRỰC TIẾP, watchdog theo project =====
    # Chạy tách Core vs UI (KHÔNG gộp cả sln): Core nhanh/ổn định, UI chậm/dễ treo trên
    # máy này — kết quả tách biệt, exit code trung thực từng phần.
    # KHÔNG dùng Start-Job (khởi động cả 1 tiến trình pwsh/job hop — cực chậm). Dùng
    # Start-Process + Wait-Process -TimeoutSeconds: watchdog THẬT, treo thì kill tree.
    Log "`n==== [2/2] dotnet test (per-project, watchdog $TestTimeoutSec s/project) ===="
    $testOut = @(); $testCode = 0; $passed = 0; $failed = 0
    # $allLogs gom TOÀN BỘ output của mọi project — nguồn đếm Passed/Failed ở dưới.
    # (Trước đây đếm từ $testOut — biến đó CHỈ chứa dòng lỗi "[EXIT n] <proj>" nên tổng kết
    #  luôn in Passed=0 Failed=0. Đếm từ log thật mới đúng.)
    $allLogs = [System.Collections.Generic.List[string]]::new()
    $projects = @(
        'tests/Printonator.Core.Tests/Printonator.Core.Tests.csproj',
        'tests/Printonator.Spool.Tests/Printonator.Spool.Tests.csproj',
        'tests/Printonator.Mcp.Tests/Printonator.Mcp.Tests.csproj',
        'tests/Printonator.UITests/Printonator.UITests.csproj'
    )
    # 5 test FlaUI (DesktopFact) chỉ chạy khi có -IncludeDesktopUi. Xóa biến khi không có
    # switch, để biến còn sót từ shell cha KHÔNG bật test desktop ngoài ý muốn.
    if ($IncludeDesktopUi) { $env:PRINTONATOR_UI_TESTS = '1' }
    else { Remove-Item Env:PRINTONATOR_UI_TESTS -ErrorAction SilentlyContinue }
    # Test FlaUI cũng giết Printonator.UI theo tên (MainWindowTests.Launch) — truyền PID app
    # user có từ trước để nó bỏ qua, nếu không app user vẫn chết khi bật -IncludeDesktopUi.
    $env:PRINTONATOR_UI_PROTECT_PIDS = if ($script:preexistingIds.Count -gt 0) {
        ($script:preexistingIds.Keys | Sort-Object) -join ','
    } else { '' }

    foreach ($proj in $projects) {
        Log "`n-- test project: $proj --"
        $logThis = Join-Path $PSScriptRoot ("test_full_$(Split-Path $proj -Leaf).log")
        $args2 = @('test', $proj, '--no-build', '-v', 'minimal')
        # Redirect stdout/stderr vào file riêng (ghi đè) — tránh giữ ống cũa Bash, chạy trực tiếp.
        $p = Start-Process -FilePath 'dotnet' -ArgumentList $args2 -NoNewWindow `
            -WorkingDirectory $root -RedirectStandardOutput $logThis `
            -RedirectStandardError "$($logThis).err" -PassThru
        # Watchdog THẬT (PS 5.1 không có Wait-Process -TimeoutSeconds): poll tới $TestTimeoutSec
        $deadline = (Get-Date).AddSeconds($TestTimeoutSec)
        while (-not $p.HasExited -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500; $p.Refresh() }
        if (-not $p.HasExited) {
            # TREO: kill toàn bộ subtree test/app UI (KHÔNG đụng browser user), tính lỗi 124, ngừng lô.
            Log "[WATCHDOG] $proj KHÔNG kết thúc trong $TestTimeoutSec s — treo. Kill subtree."
            Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
            Cleanup-Processes
            $testCode = 124
            $testOut += "[WATCHDOG TIMEOUT] $proj"
            if (Test-Path $logThis) { Get-Content $logThis | ForEach-Object { Log $_ } }
            if (Test-Path "$($logThis).err") { Get-Content "$($logThis).err" | ForEach-Object { Log $_ } }
            break  # ngừng — không chạy project sau khi một project treo
        }
        # WaitForExit() sau watchdog: bảo đảm ExitCode đã có (đọc ngay sau HasExited từng trả
        # $null → script in "RESULT: FAILED" dù mọi test xanh) và output đã flush hết vào file
        # (đọc sớm từng cắt mất dòng tổng kết / vài test ở cuối log).
        if (-not $p.HasExited) { $p.WaitForExit($TestTimeoutSec * 1000) }
        $codeThis = if ($p.HasExited) { [int]$p.ExitCode } else { 124 }
        if ($codeThis -ne 0) {
            if ($testCode -eq 0) { $testCode = $codeThis }
            $testOut += "[EXIT $codeThis] $proj"
        }
        # Gom vào $allLogs để đếm Passed/Failed ở tổng kết (xem chú thích khai báo $allLogs).
        $allLogs.Add("[PROJECT] $proj  (exit $codeThis)")
        # in log riêng của project vào cả log chính
        if (Test-Path $logThis) {
            $projLines = @(Get-Content $logThis | ForEach-Object { [string]$_ })
            foreach ($l in $projLines) { Log $l }
            if ($projLines.Count -gt 0) { $allLogs.AddRange([string[]]$projLines) }
        }
        if (Test-Path "$($logThis).err") {
            $errLines = @(Get-Content "$($logThis).err" | ForEach-Object { [string]$_ })
            foreach ($l in $errLines) { Log $l }
            if ($errLines.Count -gt 0) { $allLogs.AddRange([string[]]$errLines) }
        }
    }

    # Đếm PASS/FAIL từ output THẬT của các project (dòng "Passed: 62" / "Failed: 3" của VSTest).
    # CHÚ Ý: mỗi project in 1 dòng tổng kết → cộng dồn qua regex là đúng; nếu VSTest in nhiều
    # dòng khớp trong cùng project thì lấy dòng CUỐI của project đó để tránh đếm trùng.
    $passed = 0; $failed = 0
    $currentPassed = $null; $currentFailed = $null
    foreach ($line in $allLogs) {
        if ($line -match '^\s*\[PROJECT\]') {
            if ($currentPassed -ne $null) { $passed += [int]$currentPassed }
            if ($currentFailed -ne $null) { $failed += [int]$currentFailed }
            $currentPassed = $null; $currentFailed = $null
            continue
        }
        if ($line -match 'Passed:\s*(\d+)') { $currentPassed = $Matches[1] }
        if ($line -match 'Failed:\s*(\d+)') { $currentFailed = $Matches[1] }
    }
    if ($currentPassed -ne $null) { $passed += [int]$currentPassed }
    if ($currentFailed -ne $null) { $failed += [int]$currentFailed }

    # ===== Tổng kết rõ ràng =====
    if ($testCode -eq 0 -and $failed -eq 0) {
        Log "`nRESULT: PASSED — tests: Passed=$passed Failed=$failed  (dotnet test exit $testCode)"
        $final = 0
    }
    elseif ($testCode -eq 124) {
        # Watchdog đã can thiệp (một project treo) → kết quả KHÔNG thể đếm đầy đủ; nói rõ hơn.
        Log "`nRESULT: WATCHDOG TIMEOUT — một/nhiều project treo (xem dòng [WATCHDOG] ở trên). Passed=$passed Failed=$failed"
        $final = 124
    }
    else {
        Log "`nRESULT: FAILED — tests: Passed=$passed Failed=$failed  (dotnet test exit $testCode)"
        $final = if ($testCode -ne 0) { $testCode } else { 1 }
    }
}
finally {
    Cleanup-Processes
    # Không để biến rò ra shell gọi script.
    Remove-Item Env:PRINTONATOR_UI_TESTS -ErrorAction SilentlyContinue
    Remove-Item Env:PRINTONATOR_UI_PROTECT_PIDS -ErrorAction SilentlyContinue
    Log "END $(Get-Date -Format 'HH:mm:ss') — XEM LOG: $logFile  (dòng tổng kết ở trên)"
}

exit $final