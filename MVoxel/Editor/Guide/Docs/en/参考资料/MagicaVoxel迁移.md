# Migrate from MagicaVoxel

## Select Import Entry

- Place a .vox file in Assets and select it in the model component’s voxel data field, drag it onto the field, or add a reference from the asset context menu. Instances merge into one model with the minimum corner of its bounds at the object origin. Editing the instance embeds its voxels and leaves the source file unchanged.
- Welcome Screen "Create New from .vox": Converts models and instances in the file to project scene objects, and converts supported MATL materials to shared material assets; material appearances may need adjustment.
- In an open project, use Project → Import → Compatible voxel formats. Visible instances merge into one model with supported materials. Animated shapes and transforms become a voxel snapshot clip at 30 FPS. Select the new object to change the rate in Clip options. Snapshot import allows up to 4,096 samples and 8 million instance voxels across those samples. Keep your project for animation. Exported .vox files are static.

After importing, check object positions, layers, materials, and appearances, then save the project with Ctrl+S. Features vary slightly between formats; animations and other unrepresentable data are not guaranteed to be preserved.

## Working in MVoxel

Hierarchy manages independent objects; the Scene View is used for editing, and the Render View is used for viewing. Scene layer visibility and camera layer masks are set separately. Material slots in model components link to project shared material assets; modifying an asset affects all models referencing it.

## Exchange and Export

Prefer using native `.mvmodel` / `.mvworld` to exchange voxel data; material assets and the complete project scene must be retained together. A complete project can be saved via "Save Project As...".

"Project → Export → Compatible Formats" provides `.vox`. Export analyzes color and material compatibility loss and displays a summary for confirmation if necessary; format limitations regarding size, color, and material expression do not apply to native formats. Check results in the target software after exporting.
