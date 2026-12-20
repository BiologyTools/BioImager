# BioImager acquisition smoke checks

Run from the BioImager repository root on Windows with .NET 10, BioImager’s NuGet sources, and the same libvips and IKVM runtime used by the app.

```powershell
dotnet run --project Source/.tests/Acquisition.Smoke --configuration Release
```

The test uses the simulated camera and stage. It checks time-lapse and slide scan storage estimates, including cropped fields, pyramids, temporary files, and available destination space. It also checks streamed OME-TIFF and OME-Zarr stacks and time-lapses, packed RGB, Z/C/T order, elapsed time, exposure metadata, calibration, pyramid levels, and cropped slide regions. Classic TIFF and BigTIFF are checked for multi-level pyramids streamed into one staging file, with reduced levels linked separately to each camera plane. Stop and save checks cover finishing an in-progress Z-stack, waking a long interval, and saving exactly the captured time points in every pyramid level. The camera review checks selected planes in both formats, display colors, timing details, recorded and nominal playback intervals, preview sizing, and BigTIFF. The test also checks that cancellation removes scratch data and that an existing TIFF survives a scan aimed at the same path. Simulation settings apply only to the test process. Temporary datasets are removed on success and left at the printed path on failure.

After an unexpected exit, open **Recover interrupted scan** from the Slide Imager's **Resume** menu. Browse to the original output folder or directly to the interrupted scan's staging folder, then choose OME-TIFF or OME-Zarr. The recovered fields retain their exposure, stage coordinates and calibration in microns. A partial mosaic can be resumed from Camera Review. TIFF acquisitions retain their temporary base pixels until publication, and the scan estimate includes that storage.

When resuming an annotated scan, BioImager also saves a temporary copy of its editable ROI sidecar, native TIFF shapes and linked annotations, or Zarr label layers. Recovery can restore these annotations if the original partial scan has moved.

BioImager stores TIFF ROI and mask notes in `bioimager/roi-annotations.xml` inside the OME-Zarr dataset. This applies to Camera Review exports of standalone Z-stacks and time-lapses and to mosaic export, resume, and recovery. Saving back to TIFF reattaches notes to the current editable shapes and labels. Series exports map annotations to the destination’s Z order and preserve shapes that apply to every slice. The storage estimate includes the annotation file.

Select **ROI notes** in Camera Review to see the saved text, comments, and metadata for shapes and masks on the current Z slice, channel, and time point. The panel follows the time slider, including during playback.

Turn on **Show labels** and click a mask to open its notes. A click at an overlap displays the notes for all visible masks under the pointer. To see the whole plane again, click the background or select **Show all notes for this plane**. Changing the Z slice, channel, or time point also returns to the plane view.

```powershell
dotnet run --project Source/.tests/Acquisition.Smoke --configuration Release -- --verify-series-roi-notes
```

Before recovering a time-lapse, Z-stack, or slide scan, choose OME-TIFF or OME-Zarr in the recovery destination dialog. BioImager shows the estimated output, peak storage, and available space for that format and folder. Recovery to the original series format counts the completed stored pages or chunks and the rebuilt metadata. Series conversion preserves the captured pyramid levels and includes the temporary native image in the peak estimate. Mosaic recovery counts the temporary copy of the captured pixels and estimates the regenerated image before compression, including its pyramids, ROIs, and labels. Recovery checks that the temporary copy fits before writing it.

Open **Acquisition → Recover interrupted acquisition** in Stage Tool to find Z-stacks and time-lapses. Z-stack recovery saves completed slices as a new image and shows the recovered and planned slice counts in Camera Review. The focused check terminates simulated TIFF and Zarr stacks during capture, pyramid indexing or Zarr chunk compaction, and publication. It verifies the recovered pixels, exposure, pyramid, micron calibration, storage estimate, and cross-format export.

```powershell
dotnet run --project Source/.tests/Acquisition.Smoke --configuration Release -- --verify-stack-recovery
```

If a Z-stack time-lapse crashes, its writer fails, or a camera read or focus move fails partway through a time point, the recovery list can show that time point's completed slices. Save them as a separate OME-TIFF or OME-Zarr stack. The time-lapse contains its complete time points. Camera Review identifies the source time point for the separate stack.

```powershell
dotnet run --project Source/.tests/Acquisition.Smoke --configuration Release -- --verify-pending-stack-recovery
dotnet run --project Source/.tests/Acquisition.Smoke --configuration Release -- --verify-handled-stack-recovery
```

The **Resume Slide Scan** dialog includes ROI and label bytes in the finished output estimate. Its peak estimate also counts the temporary annotation recovery copy, which stays on disk until the scan is published. The available-space warning refreshes as those background estimates finish, including when the output format changes. The simulator compares both estimates with the files written and checks final TIFF and Zarr conversion of older label arrays repacked into sparse Zarr tiles.

Camera Review's image, series, and mosaic export dialogs estimate the editable ROIs and labels written to the selected TIFF or Zarr output. Estimates follow the chosen pyramid layout, including preserved label arrays. The space warning updates when the background estimate finishes. The simulator compares estimated annotation bytes with the TIFF XML and Zarr files written by the exporter.

Run the focused mosaic recovery check to terminate simulated TIFF and Zarr acquisitions after completed fields, test a torn field record and interrupted shared chunk write, and terminate TIFF during pyramid creation. It also checks that a recovered scan can capture the remaining fields and that annotations match a normal save in all four TIFF and Zarr source and destination combinations.

```powershell
dotnet run --project Source/.tests/Acquisition.Smoke --configuration Release -- --verify-mosaic-recovery
```

Run the focused Camera Review check for a big-endian OME-BigTIFF with reverse-ordered time points and a leading thumbnail. It checks mapped 16-bit frames and pyramid levels, playback timing, calibration in microns, stored checksums, pyramid rebuild, and OME-Zarr export.

```powershell
dotnet run --project Source/.tests/Acquisition.Smoke --configuration Release -- --verify-big-endian-bigtiff
```

Generated OME-TIFF pyramids link a calibration map from the image to the exact raster size and spacing of each reduced level. X and Y spacing doubles at every reduction, including levels where odd edge pixels are dropped. Z spacing stays fixed and unknown axes are omitted. The simulator checks the map on classic TIFF, BigTIFF, recovered time-lapses, and mosaics. The focused BigTIFF test verifies that rebuilding replaces stale spacing.

The focused test also uses different reduction sizes on two mapped time points. It verifies that automatic preview picks the smallest stored raster that can fill the requested preview size and uses the full-resolution image when a time point has no suitable reduction. Selecting a specific level uses that raster even when it is smaller than the requested preview.

In Camera Review, **Preserve pyramid** copies each native TIFF level into its own OME-Zarr array. The test compares reduced pixels, raster sizes, and independent X/Y spacing, including mapped BigTIFF time points, reversed Z order, RGB, and partial mosaics. It also checks cleanup after cancellation, after a failed reduced-level checksum, and when TIFF planes at one level have different raster sizes. A flat export can still copy healthy full-resolution planes from a TIFF with a damaged reduction.

For a saved image, series, or mosaic with reduced levels, choose **OME-TIFF**, enable **Include pyramid**, then select **Preserve existing pyramid levels**. The exporter copies the original pixels into TIFF SubIFDs and stores the original X/Y spacing in microns and offsets relative to the base image. The focused check round-trips a shifted OME-Zarr time-lapse through TIFF, verifies the reduced pixels and mask alignment, and tests cancellation and bad checksums. The full simulator covers partial and complete TIFF and Zarr mosaics, including their field records, storage estimates, cancellation while copying reduced tiles, and a shifted mosaic with sparse labels. It also covers a multichannel Z-stack and a reduced level wide enough to write across several tile stripes.

For exports from OME-Zarr to OME-Zarr, **Preserve existing pyramid levels** copies the stored image and label rasters at their own resolutions. It retains the coordinate transforms and writes known spatial units in microns. The simulator checks a time series with mixed units and a translated image grid, a multichannel Z-stack, and partial and complete mosaics. It also verifies that cancellation and invalid source checksums leave the destination free for a retry.

Camera Review writes full-resolution series pixels to OME-Zarr and OME-TIFF in bounded blocks. Very wide pyramidal TIFF exports write their base tiles in vertical stripes and verify them before building reduced levels. The focused BigTIFF test begins exporting a plane larger than a managed array can hold to Zarr, flat TIFF, and pyramidal TIFF, then cancels after the first write. The full simulator compares saved pixels, checksums, channel and Z order, timing, and physical calibration, and checks cleanup when a source plane is damaged.

Camera Review uses the selected Zarr level’s scale and translation for labels, mosaic outlines, uncaptured-area shading, and field selection. The focused check covers a TIFF reduction copied to Zarr and a translated, anisotropic grid with a shared multiscale transform. The simulator also checks odd-sized camera pyramids whose reduced rasters extend beyond the final full-resolution row or column.

To check a prebuilt Windows deployment without restoring BioImager’s packages, pass the directory containing `BioImager.dll`, its managed and native dependencies, and the `ikvm` runtime. Use a deployment with the managed dependencies alongside `BioImager.dll`.

```powershell
dotnet run --project Source/.tests/Acquisition.Smoke --configuration Release --property "BioImagerRuntimeDirectory=C:/path/to/BioImagerApp"
```

In Camera Review, choose **OME-TIFF** or **OME-Zarr** under **Export format** before exporting a mosaic field or batch. Select **Build pyramid** to add reduced resolutions where the field dimensions support them. The destination dialog shows the estimated image data before compression and space available at the selected path. A resumed batch estimates only the pending fields using the format and pyramid setting recorded in its CSV. TIFF exports write the full-resolution tiles and reduced levels into one staged file. The progress bar shows the current phase, including full-resolution writes, pyramid construction, and verification during resume. The simulator checks cropped and wide fields, packed RGB, calibration, stage coordinates, metadata, estimates, progress counts, and cleanup when an export is canceled during pyramid construction.

Both fixture commands below also write a `camera-exports` subdirectory. Camera Review exports flat copies of pyramidal time-lapses and a partial mosaic in the other format, then builds new pyramids from the flat copies. The time-lapses cover 16-bit grayscale and packed RGB with 8-bit and 16-bit samples. The BioGTK regression checks each copy through BioLib and verifies native pixels, RGB sample order, viewer calibration in microns, playback timing, and the acquisition CSV. It compares RGB colors from the tiled reader and from the Raw and Filtered display paths for flat TIFFs. Flat Zarr copies retain one native level and display through the tiled reader. Pass the fixture directory to `--verify-camera-export-fixtures` to run these checks and verify that BioGTK’s OME-TIFF re-exports retain requested exposure and interval alongside measured plane timing.

The same check uses BioGTK to convert grayscale and RGB TIFFs to OME-Zarr v2 and v3. It covers flat TIFFs, pyramids saved during camera acquisition, and pyramids rebuilt in Camera Review. It reopens each version and compares all native levels, pixel samples, logical channels, Z order, recorded timing, and the acquisition CSV. Each level keeps its X and Y pixel spacing and stage origin in microns.

When BioGTK re-exports a file-backed camera TIFF with a plane larger than 65,536 pixels to OME-TIFF, BioLib reads and writes regions of up to 256 × 256 pixels. The recovered time-lapse and source-field fixtures verify the tiled output, including odd edges and reduced levels. The camera export fixtures compare every native plane for grayscale and packed 8-bit and 16-bit RGB.

For BigTIFF exports, BioLib normalizes the dimension and pyramid-directory tag types before publishing the file. The regression reopens a strip-based BigTIFF and every directory in a tiled BigTIFF with BitMiracle, then verifies native pixels and acquisition timing through BioLib.

The TIFF round-trip check also generates ordinary two-page TIFF and BigTIFF stacks without an `ImageDescription` tag. It verifies that BioLib opens them as TIFF and that every original pixel survives OME-TIFF re-export. Separate cases use pixels per centimeter, pixels per inch, and TIFF’s default inch unit. The test checks unequal X and Y pixel sizes in microns after OME-TIFF and OME-Zarr v2/v3 export.

An ImageJ TIFF stack stores Z spacing in nanometers and a frame interval in milliseconds. The check verifies the conversion to microns and seconds, C/Z/T plane order, recorded and fixed-speed playback, and the same calibration and timing after reopening OME-TIFF and OME-Zarr v2/v3 exports.

Camera Review fixtures cover implicit OME-TIFF plane order and explicit per-plane mappings that reorder time points. They check previews, base and pyramid checksums, rebuilt TIFF metadata, and Zarr export. A UUID match also identifies the same TIFF after a rename. The test rejects duplicate, incomplete, and external mappings. Run `--verify-tiff-plane-mappings <camera OME-TIFF path>` with a pyramidal camera time-lapse that has multiple channels and slices to run these checks on their own.

BioGTK carries the saved TIFF checksums into OME-Zarr when it preserves the camera planes and native pyramid. The round-trip checks compare the saved checksum tables against the TIFF and verify every converted plane. Editing a flat TIFF invalidates its original checksum table for the new export.

Use the OME-TIFF fixture directory to retain the converted RGB16 time-lapse in both Zarr versions and test Camera Review's damage report.

```powershell
dotnet run --project Source/.tests/ZarrExportRegression --configuration Release --property "BioGTKRuntimeDirectory=C:/path/to/BioGTKApp" -- --verify-camera-export-fixtures C:/temp/biotools-tiff-fixtures --keep-rgb16-exports C:/temp/biotools-rgb16
foreach ($version in 'v2', 'v3') {
    dotnet run --project Source/.tests/Acquisition.Smoke --configuration Release -- --verify-zarr-round-trip-series "C:/temp/biotools-rgb16/rgb16-$version.ome.zarr"
}
```

The test verifies the original, then removes a full-resolution chunk and truncates a reduced-resolution chunk in a temporary copy. It checks that Camera Review finishes both checks and reports the time point, Z slice, logical channel name, and pyramid level of each failure in the CSV.

## Recovered time-lapses in BioGTK

Generate a pair of OME-TIFF and OME-Zarr fixtures by interrupting simulated camera acquisitions and recovering their completed time points. Point the regression at a BioGTK deployment with the corresponding BioLib and runtime dependencies.

```powershell
dotnet run --project Source/.tests/Acquisition.Smoke --configuration Release -- --write-recovered-time-lapse-fixtures C:/temp/biotools-recovered
dotnet run --project Source/.tests/ZarrExportRegression --configuration Release --property "BioGTKRuntimeDirectory=C:/path/to/BioGTKApp" -- --verify-recovered-time-lapse-fixtures C:/temp/biotools-recovered
```

The regression checks the linked recovery counts and BioGTK’s readout, the saved time-axis extent, native plane checksums and display tiles, measured playback timing, and calibration in microns at both resolutions. It also exports each input to OME-TIFF and OME-Zarr and verifies channel names, recovery counts, measured timing, the requested capture interval, and exact micron spacing and pixel data at every native pyramid level. The Zarr → OME-TIFF → Zarr round trip checks both v2 and v3 outputs with odd image dimensions. A separate export verifies that an uncalibrated Y axis still uses pixels while the X axis retains its measured spacing in microns.

With the corresponding BioLib build, BioGTK’s OME-TIFF progress dialog offers **Cancel** for single-image and tab saves. Progress counts the pixel bytes written across all series and pyramid levels, then reaches 100% when the output is published. The regression pauses a mixed TIFF and Zarr export partway through its first Zarr plane and pauses a Zarr-only export before its first reduced level. It checks the percentage at each pause, then verifies that cancellation stops the tile request, removes the staged TIFF, and preserves the destination. Retrying to the same path publishes every series and reports completion.

## BioGTK OME-TIFF round trip

Generate pyramidal BioImager camera time-lapses with 8-bit and 16-bit grayscale and packed RGB data. The fixtures include classic TIFF, BigTIFF saved after an early stop, a copy with elapsed time and exposure expressed in milliseconds, a series with a requested interval and no per-plane timestamps, and a partially captured mosaic. Use a fresh fixture directory and a BioGTK deployment with the corresponding BioLib and runtime dependencies alongside `BioGTK.dll`.

```powershell
dotnet run --project Source/.tests/Acquisition.Smoke --configuration Release -- --write-tiff-round-trip-fixtures C:/temp/biotools-tiff-fixtures
dotnet run --project Source/.tests/ZarrExportRegression --configuration Release --property "BioGTKRuntimeDirectory=C:/path/to/BioGTKApp" -- --verify-tiff-round-trip-fixtures C:/temp/biotools-tiff-fixtures
```

The test reopens each file through the same BioLib entry point as BioGTK. It checks logical Z/C/T order, channel names, calibration, stage positions, every plane checksum at every resolution, and whether the viewer receives the expected display tiles. It checks BioGTK playback delays for measured timing, a requested interval, and fixed FPS. The selected-plane readout shows recorded elapsed time and exposure alongside requested settings when present. The acquisition smoke test also confirms that rebuilding a pyramid preserves the requested interval.

Both fixture sets include cropped grayscale and packed RGB fields exported by Camera Review as pyramidal OME-TIFF and OME-Zarr. The regression opens those fields through BioLib and checks the native pyramid geometry, micron calibration, all native plane pixels, display tiles, and the BioGTK acquisition CSV. BioGTK’s status readout shows the source mosaic name, row and column starting at 1, and the offset from the mosaic origin in microns. Each axis uses pixels when its calibration is unavailable. The fixtures verify the readout for structured and legacy description metadata, including a legacy field with only one calibrated axis, and after re-exporting to Zarr v2 and v3.

BioGTK’s single-image and multi-series OME-TIFF saves retain the camera field’s source mosaic, calibrated offsets and native pyramid pixels. The regression exercises BioGTK’s OME export preparation and BioLib’s shared writer with TIFF and Zarr fields, including packed RGB and three independent grayscale channels. It checks the TIFF directory links, dimensions and every sample at every level, including a tab containing both flat and pyramidal fields. It also verifies that the plane metadata setting controls measured exposure and positions, that requested exposure is retained with the setting off, and that a failed save preserves an existing destination.

Per-level pixel sizes are stored in microns in the TIFF image’s source-field annotation. The round-trip fixtures check exact independent X and Y sizes, including a one-pixel-wide pyramid with X originally expressed in nanometers. The checks cover reopening the TIFF and re-exporting to Zarr v2 and v3. An uncalibrated Y axis in a legacy field stays uncalibrated.

BioGTK’s status bar shows the cursor’s offset from the displayed image origin and the current level’s pixel spacing. The fixtures check that the viewer uses microns independently on each calibrated axis, falls back to pixels on an uncalibrated axis, clears the readout outside the image, and samples the displayed Zarr level.

Draw a line with BioGTK’s Line tool or select an existing line with the Move tool to see its length in the status bar. The line remains selected after drawing. The fixtures verify that its length stays constant through zoom changes and that a diagonal spanning a partially calibrated image reports the two axis distances with their own units. The round-trip checks cover subpixel point positions, rectangles, ellipse centers and radii, ordered path vertices, text labels, annotation planes, and line measurements in OME-TIFF and Zarr v2 and v3. Label checks include the anchor, Unicode text, fractional font sizes in Zarr, and whole-pixel sizes in OME-TIFF. The fixtures include separate series in one OME-TIFF and annotations from older Zarr sidecars.

The drawing regression checks that rectangle and ellipse drags retain their first corner as the pointer changes direction and leave other annotations alone.

The mask regression checks full-resolution OME-TIFF coordinates, packed foreground bits, and axis scaling. It reopens native and coarser-grid masks as Zarr v2 and v3 labels and checks their calibrated placement, foreground pixels, and viewer hit-testing.

The whole-slide label fixture reopens a 70,001 × 70,003 image with two distant fragments of the same label on one Z/C/T plane. It checks Zarr v2, v3, and an older layout without a label catalogue, then verifies that resaving preserves both fragments and their shared label value.

The background label check holds a load open while the viewer handles another request. It checks that redraws share pending reads, saves wait for the labels to be applied on GTK, and superseded or closed views discard late results. The status bar shows “Loading Zarr labels…” after half a second on the active image. The test checks that the message clears when the request finishes, fails, or is canceled.

The BioGTK regression converts grayscale and packed RGB TIFF time-lapses to OME-Zarr and reopens the v2 and v3 outputs. It checks requested settings, the UTC acquisition start, channel-specific timing, exposure and stage positions, playback, channel layout, and pixels from each pyramid level. It verifies the stage origin and independent axis calibration across the pyramid, including mixed units and missing calibration. Shared measurements use the existing time-by-Z metadata tables. Channel-specific measurements use the corresponding `ByChannel` tables, indexed by time, Z slice, and logical channel.

The timing fixtures check that the standard OME `TimeIncrement` becomes the Zarr time-axis scale and survives export back to OME-TIFF, even when there is no requested interval or measured plane metadata. They also check that recorded timestamps drive playback when available. Transitions with missing timestamps use the nominal time-axis scale, the requested interval when that scale is unavailable, or the configured playback speed when neither is available. The acquisition start keeps its original instant and fractional seconds in UTC across classic TIFF and BigTIFF saves and appears with the same precision in BioGTK’s acquisition CSV. Zarr timestamps without a timezone leave the acquisition start blank. Mixed-unit fixtures verify Camera Review calibration and plane positions in microns, BioLib stage origins and point ROI placement, and matching micron values in the acquisition CSVs. TIFF positions expressed in reference-frame units leave their CSV fields blank. The Zarr regression checks that both full and shortened pyramid exports use microns on calibrated spatial axes while preserving the physical coordinates and corresponding pixels. It also checks that BioLib reports matching coordinates and that images and labels encoded in different units align in BioGTK.

Camera Review’s resolution menu shows spacing in µm/px for each calibrated axis. The mixed-unit fixtures cover two calibrated axes, either calibrated axis on its own, and raster dimensions when calibration is unavailable.

The main viewer checks reopen flat OME-TIFF stacks and pyramidal OME-TIFF and OME-Zarr stacks. They compare cursor offsets in microns at the base and reduced levels, and verify that the viewer clears the coordinates outside the image. An OME-TIFF fixture calibrated only along X shows microns for X and pixels for Y.

The regression also converts a partial TIFF slide mosaic and checks captured field records, the original scan plan, and native pyramid checksums in both Zarr versions. Pass `--keep-exports <empty directory>` after the TIFF fixture path to retain `converted-mosaic-v3.ome.zarr` and `converted-mosaic-v2.ome.zarr`. Pass either path to the acquisition smoke test with `--verify-zarr-round-trip-mosaic` to verify the converted fields and finish the missing field with the simulated camera.

In BioGTK, use **File → Export Acquisition Metadata** to save a CSV with the same columns as BioImager's Camera Review. The test checks a row for each logical plane in a time-lapse or each captured field and channel in a mosaic. It also checks unit conversions, requested exposure and interval, and that missing measurements remain blank.

## BioGTK OME-Zarr round trip

Generate four camera time-lapses and a partial slide mosaic with the BioImager acquisition writer, then run the BioGTK exporter against them. Use a fresh fixture directory and a deployment built from the corresponding BioGTK and BioLib sources, with `BioLib.dll` and the runtime dependencies alongside `BioGTK.dll`.

```powershell
dotnet run --project Source/.tests/Acquisition.Smoke --configuration Release -- --write-zarr-round-trip-fixtures C:/temp/biotools-zarr-fixtures
dotnet run --project Source/.tests/ZarrExportRegression --configuration Release --property "BioGTKRuntimeDirectory=C:/path/to/BioGTKApp" -- C:/temp/biotools-zarr-fixtures
```

The fixture writer also accepts the `BioImagerRuntimeDirectory` property shown above. The test reopens Zarr v2 and v3 exports separately and compares every stored pyramid plane for 8-bit and 16-bit grayscale and packed RGB data. It also checks channel labels, coordinate transforms, acquisition start, timing, exposure, measured X/Y/Z stage positions, integrity checksums, and the partial mosaic's field records and scan plan. Playback checks cover per-plane timestamps and the time scale used when a timestamp is missing. The selected-plane readout is checked with complete and sparse timing metadata. Label checks cover both export options, tile boundaries, overlapping annotations, partial edge tiles, and replacing sparse annotations on a whole-slide pyramid. The test also compares the estimated v2 image tile size with the bytes written. Failure and cancellation checks cover v3 tiles, v2 tiles, annotations, and destination collisions. The fixture directory is retained for reuse. Pass `--keep-exports C:/temp/biotools-zarr-exports` after the fixture path to keep successful exports in an empty directory.

BioGTK prepares Zarr camera time-lapses for OME-TIFF export without loading plane buffers. It saves the native levels as 256 × 256 TIFF tiles and includes edge padding and reduced levels when estimating whether BigTIFF is needed. The regressions compare the stored pixels, including partial edge tiles, and check mixed TIFF and Zarr series and preservation of the destination when the source dimensions change before writing.

The CSV regression also checks measured timing, exposure, and stage position from a Zarr time-lapse and field records from the local partial mosaic. BioGTK reports rows written and shows the total when the metadata provides one. BioImager's Camera Review counts the planes or captured field and channel rows it will write. The regressions check row counts, cancellation after writing begins, and preservation of an existing destination file.

BioGTK can export field records from an OME-Zarr mosaic opened over HTTP, HTTPS, or native S3. It also preserves the field records and scan plan when saving the complete mosaic as a local OME-Zarr pyramid. Serve the fixture directory over HTTP or host the same fixture in an S3 bucket accessible to BioGTK. Use the same mosaic in both locations to verify the CSV, the saved v3 dataset, and its v2 compatibility data. For S3, pass the dataset's `s3://` URL in place of the HTTP URL below.

```powershell
dotnet run --project Source/.tests/ZarrExportRegression --configuration Release --property "BioGTKRuntimeDirectory=C:/path/to/BioGTKApp" -- --verify-remote-mosaic-csv C:/temp/biotools-zarr-fixtures/partial-mosaic.ome.zarr http://127.0.0.1:8000/partial-mosaic.ome.zarr --keep-exports C:/temp/biotools-http-mosaic
```

To verify error handling, append dataset URLs that still serve the mosaic's metadata and image data but handle `bioimager/mosaic-fields.jsonl` differently. The first should return HTTP 404, the second should delay the response body by more than a second, and the third should serve a shorter field log. The optional fourth should immediately send a malformed JSON line and delay the rest of the response beyond four seconds. The regression checks that the CSV parser sees the first line before the download finishes and that unsuccessful saves leave no published or temporary files.

With a ZarrNET build that includes `OmeZarrReader.OpenReadAsync`, run `--verify-shared-zarr-reader <HTTP mosaic URL>` to check that both exports reuse the image reader's store. For that fixture, serve the field log only when the request includes `X-BioTools-Fixture: shared-reader` and return HTTP 403 otherwise. The remaining files should be available without the header.

Use the retained exports to resume the mosaic in BioImager's simulator. The test copies the three recorded fields and acquires the missing one at the saved stage position and focus. It verifies the completed fields and pyramid in both OME-Zarr and OME-TIFF, and checks that the original mosaic and its acquisition metadata stay intact. For exports made from a local fixture, use `mosaic-v3.ome.zarr` and `mosaic-v2.ome.zarr` in the local export directory.

```powershell
dotnet run --project Source/.tests/Acquisition.Smoke --configuration Release -- --verify-zarr-round-trip-mosaic C:/temp/biotools-http-mosaic/remote-mosaic-v3.ome.zarr
dotnet run --project Source/.tests/Acquisition.Smoke --configuration Release -- --verify-zarr-round-trip-mosaic C:/temp/biotools-http-mosaic/remote-mosaic-v2.ome.zarr
```
