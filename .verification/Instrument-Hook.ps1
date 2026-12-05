param([Parameter(Mandatory)][string]$Root)

$path = Join-Path $Root 'src/Desknav.App/SharpHookKeyboardService.cs'
$source = Get-Content -Raw $path
$start = '        void Handle(KeyboardHookEventArgs args, bool down)'
if ([regex]::Matches($source, [regex]::Escape($start)).Count -ne 1) {
    throw "Could not find the hook callback in $path"
}
$source = $source.Replace('=> Handle(args, down:', '=> Measure(args, down:')
$source = $source.Replace($start, @'
        void Measure(KeyboardHookEventArgs args, bool down)
        {
            var record = RecordHookTiming;
            if (record is null || args.Data.KeyCode != KeyCode.VcX)
            {
                Handle(args, down);
                return;
            }

            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                Handle(args, down);
            }
            finally
            {
                record(System.Diagnostics.Stopwatch.GetTimestamp() - start);
            }
        }

        void Handle(KeyboardHookEventArgs args, bool down)
'@)
$start = '    internal Task Ready => _ready.Task;'
if ([regex]::Matches($source, [regex]::Escape($start)).Count -ne 1 -or
    [regex]::Matches($source, '=> Measure\(args, down:').Count -ne 2) {
    throw "Could not wire the measurement in $path"
}
$source = $source.Replace($start, $start + "`n`n    internal static Action<long>? RecordHookTiming { get; set; }")
Set-Content -Path $path -Value $source -NoNewline -Encoding utf8
