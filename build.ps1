$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw 'Install .NET Framework 4.8 on 64-bit Windows to build SmartPaste.'
}

$common = @(
    '/nologo', '/optimize+', '/warn:4', '/warnaserror+', '/codepage:65001',
    '/platform:anycpu', '/langversion:5',
    "/r:$framework\WPF\WindowsBase.dll", "/r:$framework\WPF\PresentationCore.dll",
    "/r:$framework\WPF\PresentationFramework.dll", "/r:$framework\System.Xaml.dll"
)

Push-Location -LiteralPath $PSScriptRoot
try {
    [void][IO.Directory]::CreateDirectory((Join-Path $PSScriptRoot 'artifacts\obj'))
    & $compiler @common /out:artifacts\obj\IconBuilder.exe tools\IconBuilder.cs
    if ($LASTEXITCODE -ne 0) { throw 'Icon compiler failed.' }
    & .\artifacts\obj\IconBuilder.exe 'artifacts\obj\SmartPaste.ico'
    if ($LASTEXITCODE -ne 0) { throw 'Icon generation failed.' }

    $sources = @(
        'src\Settings.cs', 'src\Clipboard\Keyboard.cs', 'src\Clipboard\ClipboardLease.cs',
        'src\UI\Preferences.cs', 'src\Program.cs', 'src\Attachments\ChatCopies.cs',
        'src\Attachments\Attachments.cs', 'src\Clipboard\RemoteClipboard.cs',
        'src\Clipboard\VirtualFiles.cs'
    )
    # The WPF loader opens these embedded resources by their short names.
    $resources = @(
        '/win32icon:artifacts\obj\SmartPaste.ico', '/win32manifest:src\app.manifest',
        '/resource:src\UI\Main.xaml,Main.xaml', '/resource:src\UI\Add.xaml,Add.xaml',
        '/resource:src\UI\Styles.xaml,Styles.xaml'
    )
    & $compiler @common /target:winexe /out:artifacts\SmartPaste.exe @resources @sources
    if ($LASTEXITCODE -ne 0) { throw 'SmartPaste compilation failed.' }
    Get-Item -LiteralPath '.\artifacts\SmartPaste.exe'
}
finally {
    Pop-Location
}
