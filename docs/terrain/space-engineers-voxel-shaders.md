# Per-file разбор: voxel HLSL materials и terrain draw shaders

Это дополнение к [Render/GPU per-file анализу](space-engineers-render-files.md). C# описывает, как CPU готовит vertex/index buffers и draw proxies; этот документ описывает, как GPU интерпретирует voxel vertex payload, выбирает material textures и формирует пиксельный результат.

## 1. Как shader получает информацию о voxel surface

MyVoxelRenderableComponent создаёт render proxies с USE_VOXEL_DATA и DITHERED flags. Vertex payload содержит:
- position и morph position;
- normal и morph normal;
- packed material indices;
- ambient;
- voxel cell/LOD metadata.

Voxel object constants дополнительно передают voxel scale/offset и clipmap LOD. Таким образом, shader получает готовые треугольники с данными для материала; он не читает MyStorageData, Content octree или CSG provider.

## 2. Triplanar material family

### 1. Sources/VRage.Render11/Shaders/Geometry/Materials/TriplanarMaterialConstants.hlsli

GPU material parameter structure. Содержит texture-array slice indices для ColorMetal, NormalGloss и Ext слоёв, а также material scales/parameters для ближнего/дальнего mapping и detail blend. C# material manager заполняет эти структуры для каждого material definition.

### 2. Sources/VRage.Render11/Shaders/Geometry/Materials/TriplanarSingle/Declarations.hlsli

Declares single-material vertex payload and textures:
- ColorMetal texture array;
- NormalGloss texture array;
- Ext texture array;
- material interpolation/texture coordinate fields.

Это layout contract между vertex stage, pixel stage и resource binding.

### 3. Sources/VRage.Render11/Shaders/Geometry/Materials/TriplanarSingle/Vertex.hlsl

Single-material vertex-stage material hook. Для voxel path использует position_scaled_untranslated как координату трёхмерного triplanar mapping. То есть texture coordinates привязаны к voxel/local object space, а не к заранее развёрнутым UV на каждой polygon face. Это позволяет непрерывно текстурировать произвольные скалы/пещеры без отдельной UV unwrap для каждого generated triangle.

### 4. Sources/VRage.Render11/Shaders/Geometry/Materials/TriplanarSingle/Pixel.hlsl

Single-material pixel-stage. Читает material ID из interpolated voxel payload, выбирает соответствующий элемент VoxelMaterials table и вызывает triplanar sampler. Затем передаёт albedo/metalness/gloss/normal/AO/emissive в общий material output. Также вызывает dithering path для плавного LOD transition.

### 5. Sources/VRage.Render11/Shaders/Geometry/Materials/TriplanarMulti/Declarations.hlsli

Vertex/pixel payload declaration для multimaterial terrain batch. Отличается от single-material layout: vertex payload содержит несколько material indices/weights, позволяющих выбирать до трёх material layers для одной triangle batch.

### 6. Sources/VRage.Render11/Shaders/Geometry/Materials/TriplanarMulti/Vertex.hlsl

Подготавливает координаты и material payload для multi-material vertices. Voxel texture mapping использует position-based coordinates, как и single-material path; per-vertex data определяет blend/material selection.

### 7. Sources/VRage.Render11/Shaders/Geometry/Materials/TriplanarMulti/Pixel.hlsl

Для каждого pixel получает набор material indices, выбирает material constants для каждого слоя, делает несколько triplanar samples и смешивает material outputs по весам/vertex material mapping. Это позволяет одной surface triangle batch плавно смешивать материалы на переходных областях.

## 3. Triplanar sampling core

### 8. Sources/VRage.Render11/Shaders/Geometry/TriplanarSampling.hlsli

Основная технология terrain texture projection.

Сначала по normal рассчитываются веса трёх ортогональных проекций:
- X projection использует YZ coordinates;
- Y projection использует XZ coordinates;
- Z projection использует XY coordinates.

Затем ColorMetal, NormalGloss и Ext maps семплируются по texture array slices с SampleGrad. Градиенты вычисляются для каждой проекции, чтобы обеспечить правильное texture filtering/mip selection.

Основные особенности:
- texture coordinates зависят от трёхмерной позиции, поэтому UV seams на сгенерированной геометрии не требуются;
- normal задаёт веса X/Y/Z projections;
- material definitions дают texture slice indices и scale;
- high/low distance texture scales поддерживают разную детализацию материалов;
- USE_VOXEL_DATA включает voxel offset/LOD-specific behavior;
- pixel shader может отобразить текущий voxel LOD в debug mode;
- dithering path согласует переход между clipmap levels.

Это и есть material pipeline для generated terrain triangles: геометрия даёт позицию/нормаль/material IDs, shader синтезирует текстурное отображение.

### 9. Sources/VRage.Render11/Shaders/Geometry/Materials/PixelUtilsMaterials.hlsli

Общие GPU material helpers: alpha coverage, tangent/normal reconstruction, output packing, dithering и texture-debug multipliers. Triplanar pixel shaders используют их для согласованного material output.

## 4. Generic geometry pass shader files, которые terrain proxies используют

Эти файлы не являются voxel-specific algorithms сами по себе, но они исполняют terrain draw proxy в соответствующих render passes.

### 10. Sources/VRage.Render11/Shaders/Geometry/Passes/Depth/VertexStage.hlsli

Общий vertex stage depth pass. Использует material vertex payload и vertex transformation; voxel proxy задаёт его voxel transform и dithering flags.

### 11. Sources/VRage.Render11/Shaders/Geometry/Passes/Depth/PixelStage.hlsli

Общий pixel stage depth pass. Он не вычисляет terrain surface; triangles уже готовы. В depth-only path triplanar material vertex shader всё равно может выдавать нужные voxel positions, но pixel stage пишет depth result.

### 12. Sources/VRage.Render11/Shaders/Geometry/Passes/GBuffer/VertexStage.hlsli

Generic GBuffer vertex stage. Переносит transformed position, normal-related data и instance/dithering metadata к pixel stage.

### 13. Sources/VRage.Render11/Shaders/Geometry/Passes/GBuffer/PixelStage.hlsli

Generic deferred material output stage. Получает material output из voxel triplanar shader, применяет общую нормаль/AO processing и записывает base color, metalness, gloss, normal, AO, emissive и coverage в GBuffer.

### 14. Sources/VRage.Render11/Shaders/Geometry/Passes/Forward/VertexStage.hlsli

Generic forward vertex stage для terrain proxy. Передаёт world position, material payload и данные освещения.

### 15. Sources/VRage.Render11/Shaders/Geometry/Passes/Forward/PixelStage.hlsli

Generic forward pixel stage. Превращает material output в SurfaceInterface, добавляет direct/ambient/environment lighting и пишет конечный shaded color. Он не знает о CSG или octree; только о surface triangles and material samples.

## 5. Сводная GPU цепочка

1. MyRenderCellBuilder выдаёт positions, normals, ambient и material ids в packed vertex buffers.
2. MyVoxelRenderableComponent создаёт proxy с voxel scale/offset/LOD shader flags.
3. TriplanarSingle или TriplanarMulti выбирается по material batch type.
4. Vertex stage передаёт 3D texture coordinates.
5. TriplanarSampling вычисляет веса по normal и семплирует три проекции для material texture arrays.
6. Pixel output попадает в Depth, GBuffer или Forward pipeline.
7. GBuffer/Forward lighting обрабатывает уже готовый surface, не обращаясь к storage.

## 6. Что переносить в RimClone, а что не путать

- Triplanar mapping — это texture projection, а не способ построить геометрию.
- Dual Contouring/Marching Cubes создают triangles; shader только отображает их.
- Material IDs из storage должны стабильно соответствовать GPU material table.
- Voxel offset и LOD доступны shader для texture scale/morphing/debug; это не изменение исходных samples.
- RimClone может использовать отдельный shader/material system Stride, но должен сохранить triangle material attributes и texture projection rules, если требуется visual parity.
