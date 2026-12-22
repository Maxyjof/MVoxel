# Denoise a rainy street and preview EXR channels in MVoxel

[中文操作指南](OIDN.md) · [Download MVoxel for Windows](https://maxyjof.itch.io/mvoxel)

Look at the reflection just below the red umbrella. The left half and the right half both use 32 samples. We’ll export this pair and inspect the light, surface and depth data in MVoxel 0.20.0 for Windows. The export screenshots show the 0.19.0 layout. You can still follow the same steps.

![The same street at 32 samples, unfiltered on the left and denoised on the right](images/oidn/split.jpg)

## 1. Keep the camera still

Create a project from **Neon Street**. Open the **Render** tab. Check the camera at the top of the view and set **Aspect Ratio** to **16:9**. Keep the shop signs and the puddles in frame. Leave this camera in place for every export.

## Compare denoising in the Render view

1. Click **Denoising Settings** at the bottom of the Render view. Set **Denoiser** to **Intel OIDN (CPU)**. This enables path tracing.
2. Set **Run OIDN** to **Manual**. Return to the view, hold the camera still and click **Denoise Now**. Once the result appears, choose **Original**, **Denoised** or **Split View** at the bottom.
3. The left side shows the original and the right shows the result from the same samples. Drag the divider across the lettering and reflections. Double-click the divider to center it. If fine lines soften, lower **OIDN Blend** and denoise again. A value of 0 keeps the original and 1 uses the full result.

![The same samples before and after OIDN in Split View](images/oidn/previewEN.jpg)

The status shows samples per pixel (spp) for the processed image. The time in milliseconds covers the entire operation from image readback through CPU filtering to display, including time waiting for the view to update. Widen the view if the comparison controls or timing are hidden.

For automatic updates, choose **After Sampling** or **Progressive**. Progressive mode first runs at **Start at Sample**, then tries again after each **Sample interval** and processes the final image when sampling finishes. A starting value at or above the sample limit gives only the final pass. **Interactive Fast Denoise** uses the GPU while you wait. OIDN still works from the raw samples.

## Set preview and export independently

In Project Settings, **Render View** controls the preview and **Render Export View** controls output. **Copy Denoising to Export** transfers the denoising settings, keeps the export sample limit and clears temporary overrides. OIDN runs after sampling for current-camera PNG and EXR and all-camera PNG. HDR and video skip OIDN.

Editing sampling or denoising in **Render → Export → Image** changes the heading to **Sampling & Denoise · Temporary**. The changes survive closing the dialog and last only while this project stays open. Click **Use Project Settings** to clear them. The **Project → Export** shortcuts use the project export settings.

In the image export dialog, **Configure Export Denoising** opens the project defaults. If temporary overrides are active, select **Use Project Settings** first.

## 2. Save an unfiltered reference

Click **Export** in the upper right of the view. Select **Image** and **Current Camera · PNG**. Turn off **OIDN Denoise** if it is already on. Check **Enable Path Tracing** and uncheck **Fast Denoise**.

Set **Sample Count** to **32** and **Resolution** to **1280 × 720**. Check the output size above the buttons, then click **Export**.

![Export settings for the unfiltered image and the denoised PNG](images/oidn/png.jpg)

## 3. Change one setting

Open the same dialog and check **OIDN Denoise**. Keep the size and sample count unchanged. Click **Export** again. MVoxel uses path tracing and then runs Intel Open Image Denoise on the CPU. It skips the fast filter.

In the project assets panel, double-click the export folder. Click a PNG to see its preview in the Inspector. Compare the two reflections, then check the narrow gaps in the cyan letters. Smooth pavement is useful only if the lettering stays legible.

![An enlarged crop of the same neon letters in the two PNGs](images/oidn/sign.jpg)

## 4. Keep both versions in one EXR

Open **Export**, select **Current camera · EXR** and leave **OIDN Denoise** on. Click **Export**. This saves the original color, denoised color and guide channels in one image.

![Current camera EXR export with OIDN enabled](images/oidn/exr.jpg)

Select the new EXR in the export folder. In the Inspector, open **Preview Channel** under **Layered EXR**. Switch between **RGB** and **Denoised** to see the change at the same sample count. The display mapping in the preview leaves the stored linear values untouched.

![Choosing an EXR preview channel in the Inspector](images/oidn/channels.jpg)

**Albedo** is base color. **Normal** shows the direction of surfaces. **Z** records depth. **StdError** estimates uncertainty in the sampled brightness. Use it to find areas that may need more samples.

![Four guide channels from the actual street render, remapped for display](images/oidn/guides.jpg)

## Practice

Return to PNG, leave OIDN on, and raise the sample count to **128**. Export once more. Compare the neon letters and puddles with the 32-sample version. Which details improved enough to justify the extra render time?
