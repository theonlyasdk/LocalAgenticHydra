function Get-ServerAddresses {
    foreach ($adapter in [Net.NetworkInformation.NetworkInterface]::GetAllNetworkInterfaces()) {
        if ($adapter.OperationalStatus -ne 'Up' -or $adapter.NetworkInterfaceType -eq 'Loopback') { continue }
        foreach ($entry in $adapter.GetIPProperties().UnicastAddresses) {
            $address = $entry.Address
            if ($address.AddressFamily -eq 'InterNetwork' -and
                -not [Net.IPAddress]::IsLoopback($address) -and $address.IPAddressToString -notlike '169.254.*') {
                $address.IPAddressToString
            }
        }
    }
}
$script:server = $null
$script:client = $null
$script:ready = $false
$script:log = $null
$script:runtimeBrand = 'llama.cpp'
$script:processJob = [IntPtr]::Zero

function Initialize-LocalModelChatProcessJob {
    if ('LocalModelChatProcessJob' -as [type]) { return }
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class LocalModelChatProcessJob
{
    [StructLayout(LayoutKind.Sequential)]
    private struct BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EXTENDED_LIMIT_INFORMATION
    {
        public BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr jobAttributes, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint infoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    public static IntPtr CreateKillOnClose()
    {
        IntPtr job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        EXTENDED_LIMIT_INFORMATION info = new EXTENDED_LIMIT_INFORMATION();
        info.BasicLimitInformation.LimitFlags = 0x2000;
        int length = Marshal.SizeOf(typeof(EXTENDED_LIMIT_INFORMATION));
        IntPtr buffer = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            if (!SetInformationJobObject(job, 9, buffer, (uint)length))
            {
                CloseHandle(job);
                return IntPtr.Zero;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return job;
    }

    public static bool AddProcess(IntPtr job, IntPtr process)
    {
        return AssignProcessToJobObject(job, process);
    }

    public static void Close(IntPtr job)
    {
        if (job != IntPtr.Zero) CloseHandle(job);
    }
}
'@
}

function Add-LocalModelChatProcessToJob($Process) {
    if (-not $Process) { return }
    Initialize-LocalModelChatProcessJob
    if ($script:processJob -eq [IntPtr]::Zero) {
        $script:processJob = [LocalModelChatProcessJob]::CreateKillOnClose()
        if ($script:processJob -eq [IntPtr]::Zero) {
            Write-LocalModelChatLog "Could not create the cleanup job: $([Runtime.InteropServices.Marshal]::GetLastWin32Error())." 'Warning'
            return
        }
    }
    try {
        if (-not [LocalModelChatProcessJob]::AddProcess($script:processJob, $Process.Handle)) {
            Write-LocalModelChatLog "Could not add PID $($Process.Id) to the cleanup job: $([Runtime.InteropServices.Marshal]::GetLastWin32Error())." 'Warning'
        }
    } catch {
        Write-LocalModelChatLog "Could not add PID $($Process.Id) to the cleanup job: $($_.Exception.Message)" 'Warning'
    }
}

function Close-LocalModelChatProcessJob {
    if ($script:processJob -eq [IntPtr]::Zero) { return }
    [LocalModelChatProcessJob]::Close($script:processJob)
    $script:processJob = [IntPtr]::Zero
}

function Stop-LocalModelChatProcessTree($Process) {
    if (-not $Process) { return }
    $processId = $Process.Id
    try {
        & taskkill.exe /PID $processId /T /F 2>$null | Out-Null
    } catch {
        Write-Verbose "taskkill could not stop PID $processId`: $($_.Exception.Message)"
    }
    try {
        if (-not $Process.WaitForExit(3000)) {
            Stop-Process -InputObject $Process -Force -ErrorAction SilentlyContinue
        }
    } catch {
        Stop-Process -InputObject $Process -Force -ErrorAction SilentlyContinue
    }
}

function Stop-Gemma {
    if ($script:server -and -not $script:server.HasExited) {
        Write-LocalModelChatLog "Stopping llama-server (PID $($script:server.Id))."
        Stop-LocalModelChatProcessTree $script:server
    }
    if ($script:client -and -not $script:client.HasExited) {
        Write-LocalModelChatLog "Stopping OpenCode CLI (PID $($script:client.Id))."
        Stop-LocalModelChatProcessTree $script:client
    }
    $script:server = $null
    $script:ready = $false
    $script:reportedContext = $null
    $script:client = $null
}

function Resolve-LocalModelChatRuntime([string]$Source = $script:localModelChatSettings.RuntimeSource) {
    $device = $null
    if ($source -eq 'Custom') {
        if ($script:localModelChatSettings.RuntimePath -and (Test-Path -LiteralPath $script:localModelChatSettings.RuntimePath -PathType Leaf)) {
            $exe = Get-Item -LiteralPath $script:localModelChatSettings.RuntimePath
        }
    } elseif ($source -eq 'Managed') {
        $exe = Get-LocalModelChatManagedRuntime $script:localModelChatSettings.RuntimePackage
        if ($script:localModelChatSettings.RuntimePackage -eq 'cpu') { $device = 'none' }
    } else {
        $runtimes = Get-ChildItem (Join-Path (Get-LocalModelChatDataRoot) 'llamacpp-upstream\backends') -Recurse -Filter llama-server.exe -ErrorAction SilentlyContinue |
            Sort-Object { [int]([regex]::Match($_.FullName, '\\b(\d+)\\').Groups[1].Value) } -Descending
        $exe = $runtimes | Where-Object FullName -Match '\\win-cuda-[^\\]+\\' | Select-Object -First 1
        $device = 'CUDA0'
        if (-not $exe) {
            $exe = $runtimes | Where-Object FullName -Match '\\win-cpu-[^\\]+\\' | Select-Object -First 1
            $device = 'none'
            if (-not $exe) {
                $systemRuntime = Get-Command 'llama-server.exe' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
                if ($systemRuntime) {
                    $exe = Get-Item -LiteralPath $systemRuntime.Source
                    $device = $null
                } else {
                    $exe = Get-LocalModelChatManagedRuntime 'cpu'
                    if (-not $exe) {
                        $exe = Get-LocalModelChatManagedRuntime 'vulkan'
                        $device = $null
                    }
                }
            }
        }
    }
    if ($script:localModelChatSettings.RuntimeDevice -eq 'CPU only') { $device = 'none' }
    return @{ Executable = $exe; Device = $device }
}

function Get-LocalModelChatBasinKvArguments([string]$ExecutablePath, [string]$ModelPath) {
    if ($ExecutablePath -match '[\\/]bin-basinkv[\\/]' -and $ModelPath -match 'Bonsai.*PTQ1_0') {
        return @('--oasiskv', '--oasiskv-resident', '2048', '--oasiskv-cap', '8',
            '--oasiskv-index', 'sphere', '--oasiskv-beta', '0.10', '--oasiskv-kv-quant', 'wht_int4')
    }
    return @()
}

function Test-LocalModelChatBasinKvMode([string]$ExecutablePath, [string]$ModelPath, [string]$Device, [switch]$Mmproj) {
    if ($Device -eq 'none' -or $Mmproj) { return $false }
    return @(Get-LocalModelChatBasinKvArguments $ExecutablePath $ModelPath).Count -gt 0
}

function Get-LocalModelChatRuntimeBrand([string]$ExecutablePath, [string]$ModelPath, [string]$Device, [switch]$Mmproj) {
    if (Test-LocalModelChatBasinKvMode $ExecutablePath $ModelPath $Device -Mmproj:([bool]$Mmproj)) { return 'BasinKV' }
    return 'llama.cpp'
}

function Get-LocalModelChatSelectedBrand($Selection) {
    if (-not $Selection) { return 'llama.cpp' }
    $runtime = Resolve-LocalModelChatRuntime
    if (-not $runtime.Executable) { return 'llama.cpp' }
    return Get-LocalModelChatRuntimeBrand $runtime.Executable.FullName $Selection.Path $runtime.Device -Mmproj:([bool]$Selection.Mmproj)
}

function Start-Gemma($selection, [hashtable]$settings = @{}, [switch]$ForceStandard, [switch]$LanAccess) {
    if (-not $selection -or -not (Test-Path -LiteralPath $selection.Path -PathType Leaf)) {
        throw 'Select an existing GGUF model.'
    }
    $null = Confirm-Gguf $selection.Path
    $script:activeModel = $selection
    $script:activeSettings = $settings
    $script:activeContext = [int]$selection.Context
    $script:reportedContext = $null
    if ($settings.ContainsKey('ContextSize')) { $script:activeContext = [int]$settings.ContextSize }
    $runtime = Resolve-LocalModelChatRuntime
    $exe = $runtime.Executable
    $device = $runtime.Device
    if (-not $exe) { throw 'No llama-server runtime found. Open Settings to install one or choose an existing llama-server.exe.' }
    if ($settings.ContainsKey('GpuLayers') -and $settings.GpuLayers -eq 0) { $device = 'none' }
    if ($device -eq 'none' -and $settings.GpuLayers -gt 0) {
        throw 'The selected runtime is configured for CPU only. Clear GPU layers or set it to 0.'
    }
    if ($device -eq 'none' -and $settings.ExpertCache -gt 0) {
        throw 'GPU expert cache requires GPU offload. Set the expert cache to 0 for CPU mode.'
    }
    $useBasinKv = Test-LocalModelChatBasinKvMode $exe.FullName $selection.Path $device -Mmproj:([bool]$selection.Mmproj)
    $basinKvArgs = if ($useBasinKv) { @(Get-LocalModelChatBasinKvArguments $exe.FullName $selection.Path) } else { @() }
    $script:runtimeBrand = if ($useBasinKv) { 'BasinKV' } else { 'llama.cpp' }
    if ($useBasinKv -and $script:activeContext -gt 131072) { $script:activeContext = 131072 }
    $script:lanEnabled = $LanAccess.IsPresent
    $bindAddress = if ($script:lanEnabled) { [Net.IPAddress]::Any } else { [Net.IPAddress]::Loopback }
    $listener = [Net.Sockets.TcpListener]::new($bindAddress, 0)
    $listener.Start()
    try { $script:port = $listener.LocalEndpoint.Port } finally { $listener.Stop() }
    $port = $script:port
    $script:url = "http://127.0.0.1:$port"
    $script:key = [guid]::NewGuid().ToString('N')
    $script:headers = @{ Authorization = "Bearer $script:key" }
    New-Item -ItemType Directory -Path $workspace -Force | Out-Null
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss-fff'
    $script:log = Join-Path $folder "llama-$stamp.log"
    $kvArgs = @()
    $gpuArgs = @()
    if ($selection.TunedGemma -and $device -ne 'none') { $gpuArgs = @('--cpu-moe') }
    $script:gpuProfile = 'standard'
    $smi = Get-Command nvidia-smi.exe -ErrorAction SilentlyContinue
    if ($selection.TunedGemma -and $device -eq 'CUDA0' -and $smi -and -not $ForceStandard) {
        $free = & $smi.Source --id=0 --query-gpu=memory.free --format=csv,noheader,nounits 2>$null |
            Select-Object -First 1
        if ($free -match '^\s*(\d+)\s*$' -and [int]$Matches[1] -ge 7200) {
            $gpuArgs = @('--n-cpu-moe', '23')
            $kvArgs = @('--cache-type-k', 'q8_0', '--cache-type-v', 'q8_0')
            $script:gpuProfile = 'fast'
        }
    }
    if ($settings.ContainsKey('CpuExperts')) {
        $gpuArgs = @('--n-cpu-moe', $settings.CpuExperts)
    }
    if ($settings.ContainsKey('KvType') -and -not $useBasinKv) {
        $kvArgs = @('--cache-type-k', $settings.KvType, '--cache-type-v', $settings.KvType)
    }
    $optionFlags = @{
        ExpertCache = '--moe-cache-mib'
        PromptCache = '--cache-ram'
        Threads = '--threads'
    }
    foreach ($field in $optionFlags.Keys) {
        if ($useBasinKv -and $field -eq 'PromptCache') { continue }
        if ($settings.ContainsKey($field)) { $gpuArgs += @($optionFlags[$field], $settings[$field]) }
    }
    if ($settings.Count) { $script:gpuProfile = 'custom' }
    if ($device -eq 'none') { $script:gpuProfile = 'CPU' }
    if ($useBasinKv) { $script:gpuProfile = 'basinkv' }
    $layers = 'auto'
    if ($settings.ContainsKey('GpuLayers')) { $layers = $settings.GpuLayers }
    if ($device -eq 'none') { $layers = 0 }
    if ($useBasinKv -and -not $settings.ContainsKey('GpuLayers')) { $layers = 99 }
    $headroom = 1536
    if ($settings.ContainsKey('Headroom')) { $headroom = $settings.Headroom }
    $batch = 256
    if ($settings.ContainsKey('BatchSize')) { $batch = $settings.BatchSize }
    $microbatch = [Math]::Min(128, $batch)
    $parallel = 1
    if ($settings.ContainsKey('ParallelSlots')) { $parallel = [Math]::Max(1, [int]$settings.ParallelSlots) }
    $deviceArgs = if ($device) { @('--device', $device) } else { @() }
    $mmprojArgs = if ($selection.Mmproj) { @('--mmproj', $selection.Mmproj) } else { @() }
    $fitArgs = if ($useBasinKv) { @('--fit', 'off') } else { @('--fit', 'on', '--fit-target', $headroom) }
    $arguments = @(
        '--model', $selection.Path, '--alias', $selection.Id
        '--host', $bindAddress.IPAddressToString, '--port', $port, '--api-key', $script:key
        $deviceArgs
        '--gpu-layers', $layers
        $gpuArgs
        $kvArgs
        $basinKvArgs
        $mmprojArgs
        $fitArgs
        '--ctx-size', $script:activeContext
        '--parallel', $parallel, '--batch-size', $batch, '--ubatch-size', $microbatch, '--flash-attn', 'on', '--jinja'
    )
    $launch = @{
        FilePath = $exe.FullName
        WorkingDirectory = $exe.DirectoryName
        WindowStyle = 'Hidden'
        PassThru = $true
        RedirectStandardError = $script:log
        RedirectStandardOutput = Join-Path $folder "llama-$stamp.stdout.log"
        ArgumentList = ConvertTo-ProcessArgumentList $arguments
    }
    $script:server = Start-Process @launch
    Add-LocalModelChatProcessToJob $script:server
    $script:deadline = [DateTime]::UtcNow.AddMinutes(5)
    $multimodal = if ($selection.Mmproj) { ' with vision projector' } else { '' }
    Write-LocalModelChatLog "Started llama-server for '$($selection.Name)' on port $port ($($script:gpuProfile) mode, $parallel slot(s)$multimodal)."
}

function Test-GemmaReady {
    if (-not $script:server) { throw "The local $($script:runtimeBrand) server is not running." }
    if ($script:server.HasExited) {
        $tail = (Get-Content -LiteralPath $script:log -Tail 4) -join [Environment]::NewLine
        throw "llama-server exited ($($script:server.ExitCode)). $tail"
    }
    if ([DateTime]::UtcNow -ge $script:deadline) { throw 'The model timed out during loading. See the server log.' }
    try {
        $health = Invoke-RestMethod "$script:url/health" -Headers $script:headers -TimeoutSec 1
        if ($health.status -ne 'ok') { return $false }
        $reply = Invoke-RestMethod "$script:url/v1/models" -Headers $script:headers -TimeoutSec 1
        if ($reply.data.id -contains $script:activeModel.Id) {
            try {
                $props = Invoke-RestMethod "$script:url/props" -Headers $script:headers -TimeoutSec 1
                $contextSize = [long]$props.default_generation_settings.n_ctx
                if ($contextSize -gt 0) { $script:reportedContext = $contextSize }
            } catch {
                Write-LocalModelChatLog "Could not read the server context size: $($_.Exception.Message)" 'Warning'
            }
            return $true
        }
    } catch {
        Write-Verbose "llama-server is not ready yet: $($_.Exception.Message)"
    }
    return $false
}

function Get-OpenCodeConfig {
    @{
        providers = @{
            'gemma-local' = @{
                name = 'Local llama-server'
                package = '@opencode/ai/providers/openai-compatible'
                settings = @{ baseURL = "$script:url/v1"; apiKey = $script:key }
                models = @{
                    ($script:activeModel.Id) = @{
                        name = $script:activeModel.Name
                        capabilities = @{ toolCall = $true }
                        limit = @{ context = $script:activeContext; output = 1024 }
                    }
                }
            }
        }
    } | ConvertTo-Json -Depth 10 -Compress
}

function Open-GemmaCLI {
    if (-not $script:cliPath) { $script:cliPath = Find-OpenCodeCli }
    if (-not $script:cliPath -or -not (Test-Path -LiteralPath $script:cliPath)) {
        throw 'OpenCode CLI not found. Install it or set LOCALMODELCHAT_OPENCODE_CLI to its executable.'
    }
    $previous = $env:OPENCODE_CONFIG_CONTENT
    $previousConfigHome = $env:XDG_CONFIG_HOME
    try {
        $env:XDG_CONFIG_HOME = Join-Path $folder 'Config'
        $env:OPENCODE_CONFIG_CONTENT = Get-OpenCodeConfig
        $script:client = Start-Process -FilePath $script:cliPath -WorkingDirectory $workspace -PassThru -ArgumentList @(
            'mini', '--standalone', '--model', "gemma-local/$($script:activeModel.Id)"
        )
        Add-LocalModelChatProcessToJob $script:client
        $script:cliStarted = [DateTime]::UtcNow
    } finally {
        $env:OPENCODE_CONFIG_CONTENT = $previous
        $env:XDG_CONFIG_HOME = $previousConfigHome
    }
}
