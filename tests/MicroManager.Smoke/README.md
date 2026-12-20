# Micro-Manager integration smoke test

This .NET 10 console project opens the Micro-Manager configuration shipped for the demo camera, moves the simulated XY and focus stages, captures one frame, and checks that BioImager's startup code preserves the working directory. It also checks the plane count and measured positions in a captured OME-TIFF Z stack, focus restoration, time-lapse timing, and cancellation during capture and between frames. It reopens focal planes and time points with the TIFF review reader and checks the metadata used for display and playback.

Build Micro-Manager.NET 2.0.3.4 with IKVM11 8.15.5 and place the generated NuGet package in a local feed directory. From this directory, restore and run the test:

    dotnet restore --source /path/to/local-feed --source https://api.nuget.org/v3/index.json
    dotnet run --no-restore -c Release -- "/Applications/Micro-Manager-2.0.3-20240620"

Replace the argument with your Micro-Manager installation folder. Without an argument, the test uses BIOIMAGER_MICRO_MANAGER_HOME or the standard installation location. The installation must include MMConfig_demo.cfg and the DemoCamera and Utilities adapters.

For the official Intel macOS download, run this test with x64 .NET. On Apple Silicon, use the x64 .NET SDK through Rosetta. The [June 20, 2024 Micro-Manager nightly](https://download.micro-manager.org/nightly/2.0/Mac/Micro-Manager-2.0.3-20240620.dmg) matches the JNI signatures of the bundled Java bindings. An arm64 .NET process requires an arm64 build of Micro-Manager and its adapters.

To run the same check on Windows, pass an installation folder such as "C:\Program Files\Micro-Manager-2.0".

## GitHub Actions

Run the Test Micro-Manager on macOS workflow with a Micro-Manager.NET ref containing the 2.0.3.4 update. It builds the NuGet package on Windows, then runs this smoke test against the pinned Micro-Manager demo installation on an Intel macOS runner. See [the workflow](../../.github/workflows/test-micro-manager-macos.yml).
