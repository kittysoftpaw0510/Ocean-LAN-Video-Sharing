<#
.SYNOPSIS
  Makes the chat's animated stickers (assets\stickers) from Google's Noto Emoji Animation (CC BY 4.0).
.DESCRIPTION
  Run it when the list below changes; what it makes is committed and built into the app, so a build needs
  neither it nor the network. Each sticker is fetched once (the 512 px animated WebP, into .tools\stickers),
  then made small: $Size px, $Fps pictures a second, its soft edge blended onto the conversation's background
  (a GIF's pixels are either seen or not) and a GIF that loops. stickers.json lists them, by group, for the app.
#>
param([int]$Size = 80, [int]$Fps = 10, [int]$Colors = 64, [string]$Matte = "0x0F192B")
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$ffmpeg = & (Join-Path $PSScriptRoot "get-ffmpeg.ps1")
$cache = Join-Path $root ".tools\stickers"
$out = Join-Path $root "assets\stickers"
New-Item -ItemType Directory -Force $cache, $out | Out-Null

# codepoint (as Noto names its files) : what it's called in the picker
$groups = [ordered]@{
    "Faces" = "1f600:Grin 1f602:Tears of joy 1f923:Rolling on the floor 1f60a:Blush 1f607:Halo 1f609:Wink 1f60d:Heart eyes 1f970:In love 1f618:Kiss 1f61c:Tongue out 1f92a:Zany 1f60e:Cool 1f929:Star-struck 1f973:Party 1f914:Thinking 1f644:Eye roll 1f634:Asleep 1f97a:Pleading 1f622:Sad 1f62d:Sobbing 1f621:Furious 1f631:Scream 1f633:Flushed 1f92f:Mind blown 1f922:Sick 1f917:Hug 1f62e:Wow 1f480:Skull 1f4a9:Poop 1f47b:Ghost"
    "Hands" = "1f44d:Thumbs up 1f44e:Thumbs down 1f44f:Clap 1f64c:Hooray 1f64f:Please 1f44b:Wave 1f4aa:Strong 1f91d:Deal 270c_fe0f:Peace 1f440:Eyes"
    "Hearts and more" = "2764_fe0f:Heart 1f496:Sparkling heart 1f494:Broken heart 2728:Sparkles 1f525:Fire 1f4af:100 2705:Done 1f4a5:Boom 1f389:Party popper 1f38a:Confetti 1f381:Gift 1f382:Cake 1f3c6:Trophy 1f680:Rocket 1f308:Rainbow 26a1:Lightning 1f37b:Cheers 2615:Coffee 1f37f:Popcorn 1f984:Unicorn"
}
# stickers taken off the list go from the app too
Get-ChildItem $out -Filter *.gif | Where-Object { $groups.Values -join ' ' -notmatch "(^| )$([regex]::Escape($_.BaseName)):" } | Remove-Item

$list = @()
$total = 0
foreach ($g in $groups.Keys) {
    $items = @()
    foreach ($entry in ($groups[$g] -split ' (?=[0-9a-f_]+:)')) {
        $cp, $name = $entry -split ':', 2
        $src = Join-Path $cache "$cp.webp"
        if (-not (Test-Path $src)) {
            Write-Host "fetching $cp ($name)" -ForegroundColor Cyan
            Invoke-WebRequest "https://fonts.gstatic.com/s/e/notoemoji/latest/$cp/512.webp" -OutFile $src -UseBasicParsing
        }
        $gif = Join-Path $out "$cp.gif"
        $filter = "color=c=${Matte}:s=${Size}x${Size}[bg];[0:v]fps=$Fps,scale=${Size}:${Size}:flags=lanczos,format=rgba,split[fg][al];" +
                  "[al]alphaextract,lutyuv=y='if(gt(val,40),255,0)'[mask];[bg][fg]overlay=shortest=1,format=rgb24[m];[m][mask]alphamerge,split[a][b];" +
                  "[a]palettegen=reserve_transparent=1:max_colors=$Colors[p];[b][p]paletteuse=alpha_threshold=128:dither=none"
        & $ffmpeg -hide_banner -loglevel error -y -i $src -filter_complex $filter -loop 0 $gif
        if ($LASTEXITCODE -ne 0) { throw "ffmpeg failed on $cp" }
        $total += (Get-Item $gif).Length
        $items += [ordered]@{ id = $cp; name = $name }
    }
    $list += [ordered]@{ name = $g; items = $items }
}
[ordered]@{ pack = "noto"; size = $Size; groups = $list } | ConvertTo-Json -Depth 5 | Set-Content -Encoding utf8 (Join-Path $out "stickers.json")
$count = ($list | ForEach-Object { $_.items.Count } | Measure-Object -Sum).Sum
Write-Host ("{0} stickers, {1:N1} MB" -f $count, ($total / 1MB)) -ForegroundColor Green
