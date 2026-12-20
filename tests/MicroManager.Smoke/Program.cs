using BioImager;
using BioImager.Desktop;
using BitMiracle.LibTiff.Classic;
using System.Text;
using System.Xml.Linq;

if (args.Length > 1)
{
    Console.Error.WriteLine("Usage: MicroManager.Smoke [micro-manager-installation]");
    return 2;
}

try
{
    string installation = MicroManagerRuntime.FindInstallation(args.SingleOrDefault());
    string demoConfiguration = Path.Combine(installation, "MMConfig_demo.cfg");

    string workingDirectory = Directory.GetCurrentDirectory();
    var core = MicroManagerRuntime.OpenCore(demoConfiguration, installation);
    try
    {
        if (Directory.GetCurrentDirectory() != workingDirectory)
            throw new InvalidOperationException("Micro-Manager changed the process working directory.");

        Console.WriteLine(core.getVersionInfo());
        var stage = new MicroManagerStage(core);
        if (!stage.HasXY || !stage.HasFocus ||
            core.getDeviceLibrary(core.getXYStageDevice()) != "DemoCamera" ||
            core.getDeviceLibrary(core.getFocusDevice()) != "DemoCamera")
            throw new InvalidOperationException("The demo configuration must use simulated XY and focus stages.");

        var initialXY = stage.ReadXY();
        double initialZ = stage.ReadFocus();
        try
        {
            double targetX = initialXY.X + 20;
            double targetY = initialXY.Y + 30;
            double targetZ = initialZ + 5;
            var xy = stage.MoveXY(targetX, targetY);
            double z = stage.MoveFocus(targetZ);
            if (!AtPosition(xy.X, targetX) || !AtPosition(xy.Y, targetY) || !AtPosition(z, targetZ))
                throw new InvalidOperationException("The simulated stages did not reach their target coordinates.");
            Console.WriteLine($"Moved the demo stages to X {xy.X}, Y {xy.Y}, Z {z} µm.");
        }
        finally
        {
            stage.MoveXY(initialXY.X, initialXY.Y);
            stage.MoveFocus(initialZ);
        }
        var image = MicroManagerImage.Capture(core);
        int expectedBytes = checked(image.Width * image.Height * image.SampleBytes * image.SamplesPerPixel);
        if (image.Channels.Any(plane => plane.Length != expectedBytes))
            throw new InvalidOperationException("The acquired channels do not match the image layout.");

        Console.WriteLine($"Captured {image.Width} × {image.Height} demo-camera image.");

        var initialFocus = stage.ReadFocus();
        var plan = new FocusStackPlan(initialFocus + 1, initialFocus + 5, 2);
        var scratch = Directory.CreateTempSubdirectory("bioimager-stack-");
        try
        {
            string stackPath = Path.Combine(scratch.FullName, "Demo.ome.tif");
            ZStackAcquisition.Capture(core, stage, plan, core.getExposure(), stackPath, null, default);
            if (!AtPosition(stage.ReadFocus(), initialFocus))
                throw new InvalidOperationException("The Z stack did not restore the initial focus position.");

            using (var stack = Tiff.Open(stackPath, "r") ?? throw new IOException("Could not read the OME-TIFF stack."))
            {
                string tag = stack.GetField(TiffTag.IMAGEDESCRIPTION)[0].ToString();
                var ome = XElement.Parse(Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(tag)));
                XNamespace ns = "http://www.openmicroscopy.org/Schemas/OME/2016-06";
                var pixels = ome.Element(ns + "Image")!.Element(ns + "Pixels")!;
                if ((int?)pixels.Attribute("SizeZ") != plan.PlaneCount ||
                    stack.NumberOfDirectories() != plan.PlaneCount * image.Channels.Length)
                    throw new InvalidDataException("The OME-TIFF stack is missing image planes.");

                var positions = pixels.Elements(ns + "Plane").ToArray();
                if (positions.Length != plan.PlaneCount * image.Channels.Length)
                    throw new InvalidDataException("The OME-TIFF stack is missing measured Z positions.");

                foreach (var plane in positions)
                {
                    if (!AtPosition((double)plane.Attribute("PositionZ")!, plan.GetPosition((int)plane.Attribute("TheZ")!)))
                        throw new InvalidDataException("The OME-TIFF stack has incorrect measured positions.");
                }
            }

            var stackReview = new TiffReview(stackPath);
            var (stackPixels, stackWidth, stackHeight) = stackReview.Render(1, 0, 0, default);
            if (stackReview.SizeZ != plan.PlaneCount || stackReview.Channels.Count != image.Channels.Length ||
                stackWidth != image.Width || stackHeight != image.Height ||
                stackPixels.Length != stackWidth * stackHeight * 3 || !stackReview.Describe(1, 0, 0).Contains("µm"))
                throw new InvalidDataException("The viewer could not reopen the focal planes or measured positions.");

            var recorded = File.ReadAllBytes(stackPath);
            using var cancel = new CancellationTokenSource();
            try
            {
                ZStackAcquisition.Capture(core, stage, plan, core.getExposure(), stackPath,
                    _ => cancel.Cancel(), cancel.Token);
                throw new InvalidOperationException("The Z stack continued after cancellation.");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                if (!AtPosition(stage.ReadFocus(), initialFocus) ||
                    !recorded.AsSpan().SequenceEqual(File.ReadAllBytes(stackPath)) ||
                    Directory.EnumerateFiles(scratch.FullName).Count() != 1)
                    throw new InvalidOperationException("Cancellation did not restore focus and preserve the existing TIFF.");
            }

            Console.WriteLine($"Verified an OME-TIFF stack of {plan.PlaneCount} focal planes and focus restoration after cancellation.");

            string timePath = Path.Combine(scratch.FullName, "TimeLapse.ome.tif");
            var interval = TimeSpan.FromMilliseconds(200);
            TimeLapseAcquisition.Capture(core, 3, interval, 20, timePath, null, default);
            using (var lapse = Tiff.Open(timePath, "r") ?? throw new IOException("Could not read the OME-TIFF time lapse."))
            {
                string tag = lapse.GetField(TiffTag.IMAGEDESCRIPTION)[0].ToString();
                var ome = XElement.Parse(Encoding.UTF8.GetString(Encoding.Latin1.GetBytes(tag)));
                XNamespace ns = "http://www.openmicroscopy.org/Schemas/OME/2016-06";
                var pixels = ome.Element(ns + "Image")!.Element(ns + "Pixels")!;
                if ((int?)pixels.Attribute("SizeZ") != 1 || (int?)pixels.Attribute("SizeT") != 3 ||
                    lapse.NumberOfDirectories() != 3 * image.Channels.Length)
                    throw new InvalidDataException("The OME-TIFF time lapse has the wrong dimensions.");

                var times = pixels.Elements(ns + "Plane").ToArray();
                if (times.Length != 3 * image.Channels.Length)
                    throw new InvalidDataException("The OME-TIFF time lapse is missing capture times.");

                double previous = 0;
                for (int t = 0; t < 3; t++)
                {
                    double elapsed = (double)times[t * image.Channels.Length].Attribute("DeltaT")!;
                    if ((t == 0 && elapsed != 0) || (t > 0 && elapsed - previous < interval.TotalSeconds - 0.001))
                        throw new InvalidDataException("The OME-TIFF time lapse does not record the capture intervals.");
                    previous = elapsed;

                    for (int c = 0; c < image.Channels.Length; c++)
                    {
                        var plane = times[t * image.Channels.Length + c];
                        if ((int?)plane.Attribute("TheT") != t || (int?)plane.Attribute("TheC") != c ||
                            (string?)plane.Attribute("DeltaTUnit") != "s" || (double?)plane.Attribute("DeltaT") != elapsed)
                            throw new InvalidDataException("The OME-TIFF time lapse has inconsistent per-channel timing.");
                    }
                }
            }

            var lapseReview = new TiffReview(timePath);
            var (lapsePixels, lapseWidth, lapseHeight) = lapseReview.Render(0, 0, 2, default);
            if (lapseReview.SizeT != 3 || lapseReview.PlaybackDelay(0, 0, 0) < interval.TotalSeconds - 0.001 ||
                lapseWidth != image.Width || lapseHeight != image.Height ||
                lapsePixels.Length != lapseWidth * lapseHeight * 3)
                throw new InvalidDataException("The viewer could not reopen all time points or their measured timing.");

            Console.WriteLine("Reopened captured focal planes and time points with the TIFF review reader.");

            var recordedTimeLapse = File.ReadAllBytes(timePath);
            using var cancelInterval = new CancellationTokenSource();
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                TimeLapseAcquisition.Capture(core, 3, TimeSpan.FromSeconds(30), 20, timePath,
                    _ => cancelInterval.CancelAfter(200), cancelInterval.Token);
                throw new InvalidOperationException("The time lapse continued after cancellation.");
            }
            catch (OperationCanceledException) when (cancelInterval.IsCancellationRequested)
            {
                if (stopwatch.Elapsed >= TimeSpan.FromSeconds(10) ||
                    !recordedTimeLapse.AsSpan().SequenceEqual(File.ReadAllBytes(timePath)) ||
                    Directory.EnumerateFiles(scratch.FullName).Count() != 2)
                    throw new InvalidOperationException("Time-lapse cancellation did not interrupt the wait and retain the existing file.");
            }

            Console.WriteLine("Verified three timed OME-TIFF frames and cancellation during the interval.");
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }
    finally
    {
        core.delete();
    }
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error);
    return 1;
}

static bool AtPosition(double measured, double target) => Math.Abs(measured - target) <= 0.1;
