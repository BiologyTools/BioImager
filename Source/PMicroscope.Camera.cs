using System.Diagnostics;
using System.Text.Json;
using System.Windows.Forms;

namespace BioImager;

/// <summary>Camera operations for the Python Microscope device server.</summary>
public partial class PMicroscope
{
    private const string ResultPrefix = "BIOIMAGER_CAMERA_RESULT=";

    // DataClient registers a local Pyro receiver before triggering the remote camera.
    // The returned shape and bytes describe the same frame; CapturePythonFrame checks
    // them against the pixel format selected in Microscope Setup.
    private const string CameraScript = """
        import json
        import queue
        import sys
        import Pyro4

        Pyro4.config.COMMTIMEOUT = 15
        mode, uri = sys.argv[1:3]

        if mode == "capture":
            import numpy as np
            from microscope.clients import DataClient

            path = sys.argv[3]
            camera = DataClient(uri)
            enabled = False
            try:
                exposure = float(camera.get_exposure_time())
                camera.enable()
                enabled = True
                camera.trigger()
                frame, _ = camera._buffer.get(timeout=max(15.0, exposure * 3.0 + 5.0))
                frame = np.asarray(frame)
                if frame.ndim not in (2, 3):
                    raise ValueError("Camera returned a frame with an unsupported shape")
                with open(path, "wb") as output:
                    output.write(frame.tobytes(order="C"))
                result = {"width": int(frame.shape[1]), "height": int(frame.shape[0]),
                          "exposureSeconds": exposure}
            finally:
                try:
                    if enabled:
                        camera.disable()
                finally:
                    camera.set_client(None)
                    camera._proxy._pyroRelease()
        else:
            camera = Pyro4.Proxy(uri)
            try:
                if mode == "set":
                    camera.set_exposure_time(float(sys.argv[3]))
                result = {"exposureSeconds": float(camera.get_exposure_time())}
            finally:
                camera._pyroRelease()

        print("BIOIMAGER_CAMERA_RESULT=" + json.dumps(result))
        """;

    public double GetExposureSeconds()
    {
        using var result = RunCamera("get");
        return ReadPositiveExposure(result.RootElement);
    }

    public double SetExposureSeconds(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(seconds), "Enter a positive camera exposure.");
        using var result = RunCamera("set", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return ReadPositiveExposure(result.RootElement);
    }

    public (int width, int height, double exposureSeconds) CaptureImage(string rawPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawPath);
        using var result = RunCamera("capture", rawPath);
        int width = result.RootElement.GetProperty("width").GetInt32();
        int height = result.RootElement.GetProperty("height").GetInt32();
        if (width <= 0 || height <= 0)
            throw new InvalidDataException("Python Microscope returned invalid frame dimensions.");
        return (width, height, ReadPositiveExposure(result.RootElement));
    }

    private static double ReadPositiveExposure(JsonElement result)
    {
        double seconds = result.GetProperty("exposureSeconds").GetDouble();
        if (!double.IsFinite(seconds) || seconds <= 0)
            throw new InvalidDataException("Python Microscope returned an invalid exposure time.");
        return seconds;
    }

    private static JsonDocument RunCamera(string mode, params string[] arguments)
    {
        string uri = Properties.Settings.Default.PCamera;
        if (string.IsNullOrWhiteSpace(uri))
            throw new InvalidOperationException("Set the Python camera URI in Microscope Setup.");

        var start = new ProcessStartInfo("python.exe")
        {
            WorkingDirectory = Path.Combine(Application.StartupPath, "PythonMicroscope"),
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(CameraScript);
        start.ArgumentList.Add(mode);
        start.ArgumentList.Add(uri);
        foreach (string argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Could not start Python Microscope.");
        Task<string> outputRead = process.StandardOutput.ReadToEndAsync();
        Task<string> errorRead = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        string output = outputRead.GetAwaiter().GetResult();
        string error = errorRead.GetAwaiter().GetResult();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"Python Microscope camera operation failed: {error.Trim()}");

        string? result = output.Split('\n').Select(line => line.Trim())
            .LastOrDefault(line => line.StartsWith(ResultPrefix, StringComparison.Ordinal));
        if (result is null)
            throw new InvalidDataException("Python Microscope did not return camera metadata.");
        return JsonDocument.Parse(result[ResultPrefix.Length..]);
    }
}
