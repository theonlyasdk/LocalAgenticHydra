$script:ggufQuantizations = @{
    0 = 'F32'; 1 = 'F16'; 2 = 'Q4_0'; 3 = 'Q4_1'; 7 = 'Q8_0'; 8 = 'Q5_0'; 9 = 'Q5_1'
    10 = 'Q2_K'; 11 = 'Q3_K_S'; 12 = 'Q3_K_M'; 13 = 'Q3_K_L'; 14 = 'Q4_K_S'; 15 = 'Q4_K_M'
    16 = 'Q5_K_S'; 17 = 'Q5_K_M'; 18 = 'Q6_K'; 19 = 'IQ2_XXS'; 20 = 'IQ2_XS'; 21 = 'Q2_K_S'
    22 = 'IQ3_XS'; 23 = 'IQ3_XXS'; 24 = 'IQ1_S'; 25 = 'IQ4_NL'; 26 = 'IQ3_S'; 27 = 'IQ3_M'
    28 = 'IQ2_S'; 29 = 'IQ2_M'; 30 = 'IQ4_XS'; 31 = 'IQ1_M'; 32 = 'BF16'; 33 = 'Q4_0_4_4'
    34 = 'Q4_0_4_8'; 35 = 'Q4_0_8_8'; 36 = 'TQ1_0'; 37 = 'TQ2_0'; 38 = 'MXFP4'
}
$script:ggufFixedSizes = @{ 0 = 1; 1 = 1; 2 = 2; 3 = 2; 4 = 4; 5 = 4; 6 = 4; 7 = 1; 10 = 8; 11 = 8; 12 = 8 }

function Assert-GgufBytes([IO.BinaryReader]$Reader, [long]$Length) {
    if ($Length -lt 0 -or $Length -gt ($Reader.BaseStream.Length - $Reader.BaseStream.Position)) {
        throw 'The GGUF file ended unexpectedly.'
    }
}

function Read-GgufString([IO.BinaryReader]$Reader) {
    [long]$length = $Reader.ReadUInt64()
    if ($length -gt 1MB) { throw 'The GGUF metadata contains an oversized string.' }
    Assert-GgufBytes $Reader $length
    if ($length -eq 0) { return '' }
    return [Text.Encoding]::UTF8.GetString($Reader.ReadBytes([int]$length))
}

function Read-GgufScalar([IO.BinaryReader]$Reader, [uint32]$Type) {
    switch ($Type) {
        0 { return $Reader.ReadByte() }
        1 { return $Reader.ReadSByte() }
        2 { return $Reader.ReadUInt16() }
        3 { return $Reader.ReadInt16() }
        4 { return $Reader.ReadUInt32() }
        5 { return $Reader.ReadInt32() }
        6 { return $Reader.ReadSingle() }
        7 { return ($Reader.ReadByte() -ne 0) }
        8 { return (Read-GgufString $Reader) }
        10 { return $Reader.ReadUInt64() }
        11 { return $Reader.ReadInt64() }
        12 { return $Reader.ReadDouble() }
        default { throw "Unknown GGUF metadata type $Type." }
    }
}

function Skip-GgufValue([IO.BinaryReader]$Reader, [uint32]$Type) {
    if ($script:ggufFixedSizes.ContainsKey([int]$Type)) {
        Assert-GgufBytes $Reader ([long]$script:ggufFixedSizes[[int]$Type])
        [void]$Reader.BaseStream.Seek($script:ggufFixedSizes[[int]$Type], [IO.SeekOrigin]::Current)
        return
    }
    switch ($Type) {
        8 {
            [long]$length = $Reader.ReadUInt64()
            Assert-GgufBytes $Reader $length
            [void]$Reader.BaseStream.Seek($length, [IO.SeekOrigin]::Current)
        }
        9 {
            $elementType = [uint32]$Reader.ReadUInt32()
            [long]$count = $Reader.ReadUInt64()
            if ($script:ggufFixedSizes.ContainsKey([int]$elementType)) {
                $size = [long]$script:ggufFixedSizes[[int]$elementType] * $count
                Assert-GgufBytes $Reader $size
                [void]$Reader.BaseStream.Seek($size, [IO.SeekOrigin]::Current)
            } elseif ($elementType -eq 8) {
                if ($count -gt 50000000) { throw 'The GGUF metadata contains an oversized array.' }
                $stream = $Reader.BaseStream
                $streamLength = $stream.Length
                for ($index = 0; $index -lt $count; $index++) {
                    if ($streamLength - $stream.Position -lt 8) { throw 'The GGUF file ended unexpectedly.' }
                    [long]$length = $Reader.ReadUInt64()
                    if ($length -gt 1MB -or $length -gt ($streamLength - $stream.Position)) { throw 'The GGUF file ended unexpectedly.' }
                    [void]$stream.Seek($length, [IO.SeekOrigin]::Current)
                }
            } else {
                if ($count -gt 50000000) { throw 'The GGUF metadata contains an oversized array.' }
                for ($index = 0; $index -lt $count; $index++) { Skip-GgufValue $Reader $elementType }
            }
        }
        default { throw "Unknown GGUF metadata type $Type." }
    }
}

function Read-GgufMetadata([string]$Path, [int]$MaxKeys = 512) {
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
    $reader = [IO.BinaryReader]::new($stream, [Text.Encoding]::UTF8, $true)
    try {
        if ($stream.Length -lt 24) { throw 'The GGUF header is incomplete.' }
        $magic = [Text.Encoding]::ASCII.GetString($reader.ReadBytes(4))
        if ($magic -ne 'GGUF') { throw 'The file is not a GGUF model.' }
        $version = [int]$reader.ReadUInt32()
        if ($version -lt 2 -or $version -gt 3) { throw "GGUF version $version is not supported." }
        [void]$reader.ReadUInt64()
        [long]$count = $reader.ReadUInt64()
        $metadata = @{}
        $limit = [Math]::Min($count, [long]$MaxKeys)
        for ($index = 0; $index -lt $limit; $index++) {
            $key = Read-GgufString $reader
            $type = [uint32]$reader.ReadUInt32()
            if ($type -eq 9) {
                Skip-GgufValue $reader $type
                continue
            }
            $metadata[$key] = Read-GgufScalar $reader $type
        }
        return [pscustomobject]@{ Version = $version; Metadata = $metadata }
    } finally {
        $reader.Dispose()
    }
}

function Get-GgufModelInfo([string]$Path) {
    $read = Read-GgufMetadata $Path
    $metadata = $read.Metadata
    $architecture = [string]$metadata['general.architecture']
    if (-not $architecture) { $architecture = 'llama' }
    $context = 0L
    foreach ($key in @("$architecture.context_length", 'general.context_length', 'llama.context_length')) {
        if ($metadata.ContainsKey($key) -and [long]$metadata[$key] -gt 0) {
            $context = [long]$metadata[$key]
            break
        }
    }
    $quant = ''
    if ($metadata.ContainsKey('general.file_type')) {
        $quant = [string]$script:ggufQuantizations[[int]$metadata['general.file_type']]
    }
    [pscustomobject]@{
        Version = $read.Version
        Architecture = $architecture
        Name = [string]$metadata['general.name']
        Context = $context
        Quant = $quant
        ExpertCount = if ($metadata.ContainsKey("$architecture.expert_count")) { [int]$metadata["$architecture.expert_count"] } else { 0 }
        BlockCount = if ($metadata.ContainsKey("$architecture.block_count")) { [int]$metadata["$architecture.block_count"] } else { 0 }
        Metadata = $metadata
    }
}

function Confirm-Gguf([string]$Path) {
    $file = Get-Item -LiteralPath $Path -ErrorAction Stop
    if ($file.PSIsContainer -or $file.Extension -ne '.gguf') { throw 'Choose a GGUF model file.' }
    if ($file.Name -match '^(mmproj|mtp)[-.]') { throw 'Choose the main model GGUF file.' }
    if ($file.Name -match '^(.*)-(\d{5})-of-(\d{5})\.gguf$') {
        $prefix = $Matches[1]
        $index = [int]$Matches[2]
        $count = [int]$Matches[3]
        if ($index -ne 1 -or $count -lt 1) { throw 'Choose the first shard of the GGUF model.' }
        for ($shard = 1; $shard -le $count; $shard++) {
            $name = '{0}-{1:00000}-of-{2:00000}.gguf' -f $prefix, $shard, $count
            $part = Get-Item -LiteralPath (Join-Path $file.DirectoryName $name) -ErrorAction SilentlyContinue
            if (-not $part -or $part.PSIsContainer -or $part.Length -lt 24) {
                throw "A model shard is missing or incomplete: $name"
            }
        }
    }
    $stream = [IO.File]::Open($file.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
    try {
        $magic = New-Object byte[] 4
        if ($stream.Length -lt 24 -or $stream.Read($magic, 0, 4) -ne 4 -or
            [Text.Encoding]::ASCII.GetString($magic) -ne 'GGUF') {
            throw 'This file is not a complete GGUF model. Check the download.'
        }
    } finally { $stream.Dispose() }
    return $file
}

function Get-ModelWeightBytes([IO.FileInfo]$File) {
    if ($File.Name -notmatch '^(.*)-00001-of-(\d{5})\.gguf$') { return $File.Length }
    $prefix = $Matches[1]
    $count = [int]$Matches[2]
    if ($count -lt 1) { return $null }
    $bytes = 0L
    for ($shard = 1; $shard -le $count; $shard++) {
        $name = '{0}-{1:00000}-of-{2:00000}.gguf' -f $prefix, $shard, $count
        $part = Get-Item -LiteralPath (Join-Path $File.DirectoryName $name) -ErrorAction SilentlyContinue
        if (-not $part -or $part.PSIsContainer -or $part.Length -lt 24) { return $null }
        $bytes += $part.Length
    }
    return $bytes
}

function New-ModelEntry {
    param(
        [Parameter(Mandatory)][IO.FileInfo]$File,
        [string]$ModelRoot = $script:modelRoot,
        [string]$TunedPath = $script:tunedModelPath
    )
    $info = $null
    try { $info = Get-GgufModelInfo $File.FullName }
    catch { Write-LocalModelChatLog "Could not read GGUF metadata from $($File.FullName): $($_.Exception.Message)" 'Warning' }
    $isTuned = $false
    if ($TunedPath) {
        try { $isTuned = $File.FullName -eq [IO.Path]::GetFullPath($TunedPath) }
        catch { $isTuned = $false }
    }
    $fallbackName = if ($File.BaseName -eq 'model') { $File.Directory.Name } else { $File.BaseName }
    $name = if ($isTuned) { 'Gemma 4 26B A4B / Q4_K_M' }
        elseif ($info -and $info.Name) { $info.Name }
        else { $fallbackName }
    if (-not $isTuned -and $info -and $info.Quant -and $name -notmatch [regex]::Escape($info.Quant)) {
        $name = "$name / $($info.Quant)"
    }
    $id = if ($isTuned) { 'gemma-4-26b-a4b' } else { ($name.ToLowerInvariant() -replace '[^a-z0-9]+', '-').Trim('-') }
    if (-not $id) { $id = 'local-model' }
    $context = if ($isTuned) { 32768 }
        elseif ($info -and $info.Context -gt 0) { [int][Math]::Min($info.Context, 32768) }
        else { 16384 }
    $mmproj = Get-ChildItem -LiteralPath $File.DirectoryName -File -Filter 'mmproj*.gguf' -ErrorAction SilentlyContinue |
        Select-Object -First 1
    [pscustomobject]@{
        Path = $File.FullName
        Name = $name
        Id = $id
        Context = $context
        NativeContext = if ($info) { $info.Context } else { 0 }
        Architecture = if ($info) { $info.Architecture } else { '' }
        Quant = if ($info) { $info.Quant } else { '' }
        ExpertCount = if ($info) { $info.ExpertCount } else { 0 }
        Mmproj = if ($mmproj) { $mmproj.FullName } else { '' }
        TunedGemma = $isTuned
        Downloaded = [bool]$ModelRoot -and $File.FullName.StartsWith((Join-Path $ModelRoot 'HuggingFace\'), [StringComparison]::OrdinalIgnoreCase)
    }
}
