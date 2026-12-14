$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { throw "csc.exe not found at $csc" }
& $csc /nologo /target:winexe /optimize+ /out:ClipBridge.exe `
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll `
    ClipBridge.cs
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "Built ClipBridge.exe successfully." -ForegroundColor Green