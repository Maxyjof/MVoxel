# Blender Grid Export

In the project's File → Export → Compatible Export, select the Blender Grid (OBJ) for the model or entire scene. Files are written to the project's Assets/Exports folder; the entire scene includes hidden models. The OBJ saves voxel outer surfaces and vertex RGB; coordinates use MVoxel's Y axis as vertical. When importing into Blender, use Y-up and read the imported color attribute in the material nodes.

This compatible export does not save scene hierarchy, camera, lights, transparency, or MVoxel material parameters. Faces between adjacent voxels are removed; each outer surface is an independent quad, which may require significant disk space and memory for large scenes. The native project remains the complete save and exchange format.

OBJ writing can be cancelled; cancelling cleans up temporary files for this write without generating an incomplete target file.
