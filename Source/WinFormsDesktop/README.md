# BioImager WinForms acquisition app

This Windows app connects to a Micro-Manager configuration or its demo camera. It supports exposure control, image capture and TIFF export, XY and focus movement, cancellable OME-TIFF Z stacks and time lapses, and TIFF review with Z, channel, time, and recorded-time playback controls.

Install the .NET 10 SDK and Micro-Manager 2.0. Build Micro-Manager.NET 2.0.3.3 and make its package available in a local NuGet feed. From the BioImager repository root:

```powershell
dotnet restore Source/WinFormsDesktop/BioImager.WinForms.csproj --source C:\path\to\local-feed --source https://api.nuget.org/v3/index.json
dotnet run --project Source/WinFormsDesktop/BioImager.WinForms.csproj --no-restore
```

To check that the WinForms window initializes without connecting hardware, run the app with `--verify-winforms-startup`.

The app looks for Micro-Manager in `C:\Program Files\Micro-Manager-2.0`. Set `BIOIMAGER_MICRO_MANAGER_HOME` to another installation directory when needed. **Open Demo** loads its `MMConfig_demo.cfg`; **Open Configuration** selects another `.cfg` file.

The main BioImager application remains a separate WinForms project. Cross-platform UI work can reuse the acquisition and TIFF classes in `Core` without taking a dependency on these forms.
