# BioImager 5.0.0

BioImager 5.0 adds OME-Zarr workflows, a substantially improved whole-slide image viewer, and more reliable ROI editing and display.

## Highlights

- Open local and remote OME-Zarr images, including Zarr datasets supplied by URL.
- View multiscale Zarr and whole-slide images through GPU-accelerated tiled rendering.
- Navigate large images with cursor-centered zooming, normalized scrollbars, fit-to-view behavior, and an interactive overview map.
- Render the selected Z, C, and T plane correctly when browsing multidimensional Zarr data.
- Assign or disable individual red, green, and blue source channels while preserving the selection between viewer updates.
- Load histogram statistics for the displayed plane and refresh the channel tool as the image coordinate changes.
- Work with ROIs more consistently across regular, pyramidal, and whole-slide images, including improved selection handles, labels, drawing, movement, and coordinate transforms.
- Use Fiji.NET integration from the BioImager workflow.

## Image viewer improvements

- Reworked tile loading and caching so plane, channel, level, and image changes invalidate stale GPU textures.
- Added safe handling for partial tiles at image boundaries.
- Improved initial centering, zoom limits, mouse-wheel behavior, status text, and resizing.
- Added a responsive overview preview with a visible viewport rectangle and click-and-drag navigation.
- Preserved the image loader's initial Z/C/T coordinate instead of resetting newly opened data to the first plane.
- Improved RGB and filtered display for Zarr sources, including grayscale rendering of the selected channel.
- Improved layout when the status panel, controls, or slide scrollbars are hidden.

## ROI and tool improvements

- Improved ROI rendering and hit testing at different zoom levels.
- Improved editing for point, line, rectangle, ellipse, polygon, polyline, freeform, and label ROIs.
- Improved ROI overlays on GPU-rendered whole-slide images.
- Improved copy, paste, delete, draw, fill, and per-channel ROI visibility behavior.

## Packaging and integration

- Updated the application to .NET 10 for Windows.
- Updated NuGet packaging metadata for the 5.0.0 release.
- Uses the packaged BioLib dependency for release builds.
- Removed obsolete SkiaSharp desktop and GTK view imports.

## Notes

- OpenSlide must be installed and its native binaries must be available on `PATH` to use OpenSlide-backed formats.
- Hardware-accelerated rendering still depends on a working OpenGL driver.

