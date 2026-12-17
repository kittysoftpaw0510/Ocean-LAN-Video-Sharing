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
    "Faces" = "1f600:Grin 1f603:Big smile 1f601:Beaming 1f606:Laughing 1f605:Phew 1f602:Tears of joy 1f923:Rolling on the floor 1f972:Happy tears 1f642:Smile 1f643:Upside down 1f60a:Blush 1f607:Halo 1f609:Wink 1f60c:Relieved 1f60d:Heart eyes 1f970:In love 1f618:Kiss 1f60b:Yum 1f61c:Tongue out 1f92a:Zany 1f60e:Cool 1f913:Nerd 1f920:Cowboy 1f929:Star-struck 1f973:Party 1f911:Money 1f60f:Smirk 1f914:Thinking 1f928:Raised eyebrow 1f9d0:Monocle 1f92d:Giggle 1f92b:Shush 1fae3:Peeking 1f917:Hug 1f610:Neutral 1f612:Unamused 1f644:Eye roll 1f62c:Grimace 1fae0:Melting 1f971:Yawn 1f634:Asleep 1f924:Drool 1f97a:Pleading 1f979:Holding back tears 1f614:Pensive 1f61f:Worried 1f615:Confused 1f622:Sad 1f62d:Sobbing 1f629:Weary 1f630:Anxious 1f628:Scared 1f62e:Wow 1f631:Scream 1f633:Flushed 1f92f:Mind blown 1f635_200d_1f4ab:Dizzy 1f974:Woozy 1f975:Hot 1f976:Cold 1f922:Sick 1f927:Sneeze 1f637:Mask 1f620:Angry 1f621:Furious 1f92c:Cursing 1f608:Devil 1f921:Clown 1f480:Skull 1f47b:Ghost 1f47d:Alien 1f916:Robot 1f4a9:Poop 1f648:See no evil 1f639:Cat laughing 1f63b:Cat in love"
    "Hands" = "1f44d:Thumbs up 1f44e:Thumbs down 1f44c:OK 1f44f:Clap 1f64c:Hooray 1f64f:Please 1f44b:Wave 270b:High five 1f44a:Fist bump 1f4aa:Strong 1f91d:Deal 270c_fe0f:Peace 1f91e:Fingers crossed 1f918:Rock on 1f919:Call me 1f91f:Love you 1faf6:Heart hands 1f90c:Pinched fingers 1f449:Over there 1f446:Up there 1faf5:You 1f450:Open hands 1f485:Nails done 1f440:Eyes 1f9e0:Brain"
    "Hearts" = "2764_fe0f:Heart 1f9e1:Orange heart 1f49b:Yellow heart 1f49a:Green heart 1f499:Blue heart 1f49c:Purple heart 1fa77:Pink heart 1f5a4:Black heart 1f90d:White heart 1f496:Sparkling heart 1f495:Two hearts 1f49e:Revolving hearts 1f493:Beating heart 1f498:Cupid 2764_fe0f_200d_1f525:Heart on fire 1f494:Broken heart 1f48b:Kiss mark 1fac2:Hugging"
    "Party and more" = "1f389:Party popper 1f38a:Confetti 1f388:Balloon 1f386:Fireworks 1f381:Gift 1f382:Cake 1f3c6:Trophy 1f947:Gold medal 2728:Sparkles 2b50:Star 1f31f:Glowing star 1f525:Fire 1f4af:100 2705:Done 274c:No 2753:Question 2757:Exclamation 26a0_fe0f:Warning 1f4a5:Boom 26a1:Lightning 1f4a1:Idea 1f4ac:Speech bubble 1f514:Bell 1f4e3:Megaphone 1f6a8:Siren 23f0:Alarm clock 231b:Hourglass 1f4b8:Money with wings 1f48e:Gem 1f451:Crown 1f4a3:Bomb 1f680:Rocket 2708_fe0f:Airplane 1f3af:Bullseye 26bd:Football 1f3c0:Basketball 1f3b8:Guitar 1f3b6:Music 1f4f8:Camera flash 1f3ac:Clapper 1f4fa:TV"
    "Animals and nature" = "1f415:Dog 1f43c:Panda 1f98a:Fox 1f43b:Bear 1f981:Lion 1f405:Tiger 1f412:Monkey 1f416:Pig 1f438:Frog 1f407:Rabbit 1f984:Unicorn 1f996:T-rex 1f427:Penguin 1f989:Owl 1f424:Chick 1f422:Turtle 1f419:Octopus 1f42c:Dolphin 1f433:Whale 1f98b:Butterfly 1f41d:Bee 1f339:Rose 1f338:Cherry blossom 1f340:Four-leaf clover 1f335:Cactus 1f31e:Sun 1f308:Rainbow 1f327_fe0f:Rain 2744_fe0f:Snowflake 26c4:Snowman 1f30a:Wave 1f30d:Earth"
    "Food and drink" = "2615:Coffee 1f9cb:Bubble tea 1f37b:Cheers 1f942:Clink 1f37e:Champagne 1f377:Wine 1f379:Tropical drink 1f37f:Popcorn 1f355:Pizza 1f354:Burger 1f32d:Hot dog 1f32e:Taco 1f35d:Spaghetti 1f35c:Noodles 1f373:Cooking 1f369:Doughnut 1f36a:Cookie 1f366:Ice cream 1f353:Strawberry 1f349:Watermelon 1f34e:Apple 1f951:Avocado"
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
