# Migrate from MagicaVoxel
## Import .vox
New Project: In the welcome screen, select "New from .vox" to convert models, instances, and supported materials.
Existing Project: Select "Project > Compatible Import (.vox / .qb / .schem)" to generate editable native model assets; this entry does not perform material conversion upon new project creation.
After import, check positions, layers, and materials, then save with Ctrl+S. Data formats differ, so animations and other data may not be preserved.
Supports MagicaVoxel files with MAIN root block sub-block lengths of -1 (extending to the file end); no need to modify or re-export the original file first. Internal data blocks still perform length and boundary checks, reporting errors for truncated or corrupted data.
Text translation and rotation in the scene view are converted to the MVoxel coordinate system to preserve model instance positions and orientations.
Import restores instance positions to the model size center and compensates for offsets from native asset cropping blank edges. Projects generated before this fix will not automatically rearrange; recreate the project from the original .vox file and check results.
Coordinate conversion preserves scene handedness to avoid mirroring building arrangements caused by simply swapping Y/Z axes; compatible exports use the corresponding inverse transformation.
## Export and Exchange
In "Project > Export > Compatible Export", select .vox, read compatibility loss warnings, and check results in the target software.
> When exchanging between MVoxel projects, prefer native format to preserve materials; .vox limitations do not apply to native format.

## Continue Reading

[View Assets and Render](资产与渲染.md#Manage Assets)
