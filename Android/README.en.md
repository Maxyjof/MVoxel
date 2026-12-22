# MVoxel for Android 0.19.0

[Download the Android APK](https://maxyjof.itch.io/mvoxel) · [Chinese guide](README.md)

One APK supports phones and tablets running Android 8.0 or later. Choose the Android download and allow installation from your browser or file manager if Android asks. You can update the signed 0.18.0 release in place. If you used a locally signed preview or debug build, save your projects outside the app before removing that build.

![Dark theme on a portrait phone and a landscape tablet](dark.png)

## Language and appearance

Tap the gear, then **Language**. Choose **System**, **English** or Simplified Chinese. System uses Simplified Chinese on Chinese devices and English elsewhere. The choice persists across restarts. The pilot’s built-in part labels change with the interface. Your own part names stay as entered.

The same gear opens the theme strip. Choose Soft, Dark, Graphite, High contrast or Ocean. Soft is the default. Swipe sideways to see additional choices. The theme changes the controls without recoloring the model.

## Animate a wave

1. Open the pilot and tap **Animate**. On a phone, open **Inspect**, tap the part selector and choose **Left forearm**. On a wide tablet you can select it directly in the hierarchy.
2. Enter **15** in **Frame**, set **Rotate Z** to **76**, then tap **Add key** (the diamond with a plus). An unkeyed pose is temporary. On a short screen look for the key controls in the scrollable tool strip on the left.
3. Scrub to frame 30 and set a lower angle. Add another key, then raise the arm again at frame 45 and key that pose. Tap **Play**. The clip runs from frame 0 through 60.
4. In **Export**, choose **Format** and **Landscape 16:9**. Tap **Export MP4**, choose a destination and keep the app running until the export finishes. The clip contains 61 frames of keyed motion at 30 fps without audio or editor overlays. H.264 support varies by device. **Export PNG** saves one frame.

## Edit and save

Drag empty space to orbit. Use two fingers to pan and zoom. Select a part to see its skeleton and tap empty space to hide it. In **Model**, choose a brush and tap or drag over the selected part. A second finger cancels an unfinished brush stroke before navigation begins.

Use **File → Save mobile project** to keep hierarchy, keyframes, materials and the camera in a portable .mvmobile file. On narrow screens the MVoxel logo opens the file menu. Drafts and local copies disappear when app data is cleared or the app is removed.

Use **Export posed model** to exchange a single flattened pose with desktop MVoxel. The mobile editor supports up to 64 parts and 100,000 voxels. Full desktop projects, multi-bone skinning, cloth and desktop ray tracing are outside this version.

The screenshots show the Android 16 emulator. Physical pen behavior and performance on individual devices have not been verified.
