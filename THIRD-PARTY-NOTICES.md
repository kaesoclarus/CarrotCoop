# Third-party software

CarrotCoop's own code is MIT-licensed (see `LICENSE`). The release zip also contains the third-party software below,
unmodified, under their own licences. Their licence texts are in the zip's `files/licenses` folder (and in `licenses/`
in this repository).

| Component | What it's for | Licence | Source |
|---|---|---|---|
| BepInEx 6 (IL2CPP) | Loads the mod into the game | LGPL-2.1 | https://github.com/BepInEx/BepInEx |
| UnityDoorstop (`winhttp.dll`) | Starts BepInEx with the game | LGPL-2.1 | https://github.com/NeighTools/UnityDoorstop |
| Il2CppInterop | Lets C# code talk to the game's IL2CPP code | LGPL-3.0 | https://github.com/BepInEx/Il2CppInterop |
| HarmonyX (`0Harmony.dll`) | Hooks game methods | MIT | https://github.com/BepInEx/HarmonyX |
| MonoMod | Used by HarmonyX | MIT | https://github.com/MonoMod/MonoMod |
| Cpp2IL (incl. LibCpp2IL, Cpp2IL.Core, Disarm, WasmDisassembler, StableNameDotNet) | Reads the game's code during setup | MIT | https://github.com/SamboyCoding/Cpp2IL, https://github.com/SamboyCoding/Disarm |
| AsmResolver | Used by Il2CppInterop / InteropGen | MIT | https://github.com/Washi1337/AsmResolver |
| Mono.Cecil | Used by Il2CppInterop | MIT | https://github.com/jbevain/cecil |
| Iced | x86 disassembler used by Il2CppInterop | MIT | https://github.com/icedland/iced |
| Capstone.NET (`Gee.External.Capstone`) | ARM disassembler used by Cpp2IL | MIT | https://github.com/9ee1/Capstone.NET |
| AssetRipper.CIL, AssetRipper.Primitives | Used by Cpp2IL | MIT | https://github.com/AssetRipper |
| SemanticVersioning | Used by BepInEx | MIT | https://github.com/adamreeve/semver.net |
| Dobby (`dobby.dll`) | Native hooking used by BepInEx | Apache-2.0 | https://github.com/jmpews/Dobby |
| .NET runtime | Bundled with BepInEx (`dotnet` folder) and inside `InteropGen.exe` | MIT | https://github.com/dotnet/runtime |

`InteropGen.exe` is CarrotCoop's own setup tool (source in `InteropGen/`), published as a self-contained single file:
it contains the .NET runtime and the Il2CppInterop generator libraries listed above, unmodified. To rebuild it from
source, see the README.

**Not included:** no files from Quadrillion Carrots. The interop files the mod needs are generated on each player's PC
from their own copy of the game during install.
