# Per-file разбор: meshing, geometry cache, physics и navigation

Здесь описаны файлы, которые превращают storage samples в triangles, ускоряют геометрические запросы, создают collision shapes и строят навигационную поверхность. Все эти подсистемы используют общую базу данных, но не разделяют один mesh cache.

## A. Контракт поверхности и формат результата

### 1. Sources/Sandbox.Game/Engine/Voxels/IMyIsoMesher.cs

Определяет контракт surface reconstruction и общий буфер результата.

MyIsoMesherArgs передаёт IMyStorage и MyCellCoord geometry cell. IMyIsoMesher описывает два пути: построить mesh для geometry cell или bounded storage range + LOD.

MyIsoMesh — общий формат triangle surface:
- Positions — normalized positions;
- Normals — surface normals;
- Materials — material index по vertex;
- Cells — исходная voxel-cell position для каждого vertex;
- Ambient — ambient/occlusion coefficient;
- Triangles — тройки ushort vertex indices;
- PositionScale/PositionOffset — восстановление мирового/local положения из normalized coordinates;
- CellStart/CellEnd — границы source range.

Это важнейший переход между volume и triangle consumers: mesher не знает, кто далее будет использовать surface — render cell builder, physics или navigation.

### 2. Sources/Sandbox.Game/Engine/Voxels/MyVoxelVertex.cs

Расширенный промежуточный vertex layout. Помимо Position/Normal/Material содержит PositionMorph, NormalMorph, MaterialMorph и AmbientMorph, а также cell coordinate.

Morph fields нужны render LOD transition: один high-detail vertex хранит target attributes для coarse mesh, чтобы GPU мог смешивать геометрию/материал/ambient. Physics path использует обычные positions и triangles; morphing не является обязательной частью storage.

### 3. Sources/Sandbox.Game/Engine/Voxels/MyVoxelTriangle.cs

Компактный triangle index: три ushort индекса на массив вершин. Это формат результата mesher и источник треугольных faces для physics/raycast/render assembly.

Ограничение ushort локально для одного mesh payload. Позднее render-cell batching может переключить общий index buffer на uint, если объединённое число вершин превысит 65535.

### 4. Sources/Sandbox.Game/Engine/Voxels/MyVoxelMaterialRequestHelper.cs

Thread-static контекст material/occlusion sampling при contouring. Флаги WantsOcclusion и IsContouring позволяют запросам материалов понимать, что они происходят в рамках подготовки поверхности. ContouringFlagsProxy обеспечивает сброс этого контекста по завершении операции.

Это не хранилище материалов и не генератор: это scoped per-thread metadata, связывающая mesher и provider material calculations.

### Дополнительный конфигурационный файл mesher

`Sources/Sandbox.Game/Game/MyPerGameSettings.cs` выбирает конкретную реализацию `IMyIsoMesher` для игры. В открытом snapshot default — `MyDualContouringMesher`; `MyMarchingCubesMesher` оставлен рядом как альтернативная реализация, но его назначение закомментировано. Это точка конфигурации, из которой `MyPrecalcComponent.IsoMesher` получает thread-local экземпляр выбранного mesher.

## B. Surface reconstruction алгоритмы

### 5. Sources/Sandbox.Game/Engine/Voxels/MyDualContouringMesher.cs

Выбранный default mesher в MyPerGameSettings.cs.

Технология:
1. Выбрать bounded geometry/render cell range и LOD.
2. Добавить halo samples для нормалей и overlap с соседними областями.
3. Pin storage на время read/meshing.
4. Прочитать Content через IMyStorage.ReadRange.
5. Использовать request flags и ContainsIsoSurface/empty/full knowledge для early-out.
6. Передать native Content/Material arrays в VRage.Native.IsoMesher.Calculate.
7. Отдельно запросить surface Material и, если требуется, Occlusion.
8. Запустить native CalculateMaterials/Finish.
9. Заполнить MyIsoMesh и вернуть его вызывающему.

В этом C# классе виден orchestration layer: bounded data read, native calls, материализация атрибутов и позиционный unpacking. Сам native solver в данном архиве не показан; нельзя на основании одного wrapper заявлять внутреннюю формулу QEF или конкретную структуру vertex placement.

Особенно важен halo. Он нужен для корректных нормалей и stitching на границе соседних cells. Если RimClone вырежет overlap ради уменьшения буфера, он рискует получить швы и неправильные крайние нормали.

### 6. Sources/Sandbox.Game/Engine/Voxels/MyMarchingCubesMesher.cs

Альтернативный mesher, не выбранный default в этом source snapshot. Реализует классический Marching Cubes более явно в C#.

Технология:
- загружает Content/Material bounded range в MyStorageData;
- sample-ит восемь вершин каждого cube;
- формирует 8-bit cube index сравнениями с iso level;
- EdgeTable указывает пересекаемые рёбра;
- TriangleTable задаёт топологию triangles;
- interpolates edge crossings;
- вычисляет нормали по конечным разностям Content;
- использует temporary voxel cache для значений/нормалей/ambient и edge vertex cache для повторного использования вершин;
- собирает MyIsoMesh с тем же выходным контрактом, что и Dual Contouring.

Это отдельная реализация IMyIsoMesher и полезная контрольная точка для понимания классической polygonization. Она не должна смешиваться с фактическим active default path Dual Contouring.

### 7. Sources/Sandbox.Game/Engine/Voxels/MyMarchingCubesConstants.cs

Таблицы и топологические константы Marching Cubes: EdgeTable, triangle case lookup, edge/corner mappings. Это данные алгоритма polygonization, а не storage/renderer code.

## C. Geometry cache для пересечений

### 8. Sources/Sandbox.Game/Engine/Voxels/MyVoxelGeometry.cs

Отдельная CPU-геометрия voxel map для raycasts и spatial intersections.

Технология:
- дискретизирует storage на 8³ geometry cells;
- для line test выполняет cell-grid sweep и сортирует посещение по расстоянию;
- только для потенциально пересекаемых cells получает/строит triangle mesh;
- использует кэш не-empty cell data и отдельную bitset-like LRU cache пустых ячеек;
- тестирует triangles и их bounds;
- после Storage.RangeChanged удаляет затронутые geometry cell records.

Этот cache предназначен прежде всего для самых подробных geometry cells LOD0 и physics/raycast запросов. Он не равен render clipmap: camera не управляет им, и render cell size другая.

### 9. Sources/Sandbox.Game/Engine/Voxels/MyVoxelGeometry.CellData.cs

CPU storage одной geometry cell после построения поверхности.

Файл копирует positions/triangles, хранит PositionOffset/PositionScale, число vertices/triangles и лениво строит MyOctree triangle accelerator. Это отдельная CPU-копия mesh data, чтобы ray/shape intersections не зависели от времени жизни временного MyIsoMesh.

### 10. Sources/Sandbox.Game/Engine/Utils/MyOctree.cs

Triangle spatial accelerator, используемый CellData. Это не voxel storage octree. Его листья содержат геометрические элементы/треугольники и позволяют отбрасывать группы треугольников при line intersection.

Важно разделять:
- MySparseOctree — иерархия объёмных byte values;
- MyOctree — пространственная структура поиска по surface triangles.

Они имеют похожее имя, но разные данные и цели.

## D. Job system подготовки

### 11. Sources/Sandbox.Game/Engine/Voxels/MyPrecalcJob.cs

Базовый тип фоновой/precalculation задачи. Определяет DoWork, Cancel, OnComplete, Priority, IsValid и completion callback.

В том же файле MyWorkTracker хранит задачи по ID:
- Add регистрирует работу;
- Invalidate помечает результат устаревшим;
- Cancel удаляет задачу;
- Complete снимает ID после завершения.

Это механизм защиты от race между storage invalidation и уже запущенным mesh/physics build. Задача может завершиться, но её результат не обязан быть принят, если данные изменились во время расчёта.

### 12. Sources/Sandbox.Game/Engine/Voxels/MyPrecalcComponent.cs

Центральный session component для precalc tasks.

Он:
- держит очередь добавленных и сортируемых jobs;
- сортирует по Priority;
- запускает work через Parallel scheduler;
- ограничивает precalculation budget по конфигурации/количеству CPU;
- обрабатывает completion на update thread;
- координирует physics batches и cancellation commands;
- предоставляет thread-local mesher instance.

Это историческая VRage job architecture на ParallelTasks. Для RimClone важно разделение CPU computation и game/render update threads, но конкретную scheduler/locking реализацию не нужно копировать буквально.

### 13. Sources/Sandbox.Game/Engine/Voxels/MyPrecalcJobRender.cs

Одна render-cell build job.

Start получает Storage, ClipmapId, cell coordinate/LOD, WorkId, priority callback и tracker. DoWork:
- вычисляет bounded range render cell с overlap;
- проверяет IsoMeshCache (4096 capacity; UseIsoCache по умолчанию false);
- запускает IMyIsoMesher;
- при включённом morphing может построить coarse LOD mesh;
- передаёт результаты в MyRenderCellBuilder.

OnComplete проверяет validity/cancellation/storage lifetime. Только valid result отправляется через MyRenderProxy.UpdateClipmapCell. Если результат инвалидирован во время расчёта, job может быть перезапущен. Jobs переиспользуются через object pool.

### 14. Sources/Sandbox.Game/Engine/Voxels/MyPrecalcJobPhysicsBatch.cs

Batch build collision shapes для группы geometry cells на одном LOD. Использует pooled job, принимает набор cell coordinates, строит mesh для каждой cell, преобразует непустые mesh в Havok shapes, пустые области помечает Empty shape, затем передаёт пакет в MyVoxelPhysicsBody.OnBatchTaskComplete.

Это bulk path для обновления сразу нескольких dirty collision cells.

### 15. Sources/Sandbox.Game/Engine/Voxels/MyPrecalcJobPhysicsPrefetch.cs

Отдельная per-cell job для заранее запрашиваемой физической формы. Она умеет:
- построить mesh из storage и создать collision shape;
- либо получить simple shape и преобразовать его в compressed mesh shape.

Результат возвращается в physics body и снимается с work tracker. Этот путь помогает подготовить collision geometry до того, как физическому телу понадобится blocking request.

## E. Физическая геометрия

### 16. Sources/Sandbox.Game/Engine/Voxels/MyVoxelPhysicsBody.cs

Основная voxel collision subsystem.

Она создаёт Havok rigid body с uniform-grid shape, в который ячейки geometry grid устанавливаются как child shapes. По dirty bounds определяет набор изменившихся geometry cells, инвалидирует их и ставит на пересборку. Есть LOD0 и опциональный LOD1 physics path, predictive range от близких объектов, prefetch и batch processing.

CreateMesh читает storage в пределах 8³ geometry cell плюс overlap border и использует тот же IMyIsoMesher contract, но без render materials/ambient. CreateShape преобразует MyIsoMesh в HkGeometry/HkShape. Physics cache содержит Havok shapes, а не GPU mesh buffers.

### 17. Sources/Sandbox.Game/Game/Entities/MyVoxelPhysics.cs

Специализированная physics entity для участков планеты. Привязана к parent MyPlanet и локальному storage range/transform. Передаёт storage changes в physics body, обновляет до/после simulation и поддерживает ray prefetch. Это позволяет планете иметь несколько ограниченных physics regions вместо одного огромного rigid body.

### 18. Sources/Sandbox.Game/Game/Entities/Planet/MyPlanet.cs

Игровой владелец planet physics sectors. В нём описан PHYSICS_SECTOR_SIZE_METERS = 1024, создание MyVoxelPhysics для нужных областей, обновление predicted physical boxes и связывание с planet storage. Само создание Havok child shape делегируется MyVoxelPhysicsBody.

## F. Navigation mesh

### 19. Sources/Sandbox.Game/Game/AI/Pathfinding/MyVoxelNavigationMesh.cs

Voxel navmesh строится из surface triangles, но является независимым derived representation.

Технология:
- dirty bounds маркируются после Storage.RangeChanged;
- изменённые cells ставятся в приоритетную очередь;
- AddCell получает mesh геометрической cell;
- degenerate/duplicate vertices анализируются и объединяются;
- triangles вставляются в winged-edge mesh;
- ребра разделяются на внутренние и внешние для подключения соседних cells;
- строятся connected components и high-level navigation primitives;
- дальние cells постепенно удаляются;
- FindPath/FindPathGlobal работает по nav graph.

Navmesh не рендерится как terrain surface и не заменяет collision mesh. Он хранит топологию проходов и связность для AI.

### 20. Sources/Sandbox.Game/Game/AI/Pathfinding/MyVoxelConnectionHelper.cs

Помощник стыковки рёбер navmesh cells. Он считает внутренние рёбра по ориентированным парам vertex indices, а внешние ищет по пространственным координатам с epsilon tolerance. Соседние cell vertices могут немного отличаться из-за независимой подготовки, поэтому matching по позиции нужен для внешних boundary edges.

Этот файл — ключ к корректному сшиванию navmesh между отдельно построенными voxel cells.

### 21. Sources/Sandbox.Game/Game/AI/Pathfinding/MyVoxelHighLevelHelper.cs

Из triangles одной navmesh cell вычисляет connected components, присваивает high-level primitive indices, отслеживает направления, в которых уже исследованы соседи, и обновляет граф компонент между cells. Это иерархический navigation layer над низкоуровневыми triangle primitives.

### 22. Sources/Sandbox.Game/Game/AI/Pathfinding/MyVoxelPathfinding.cs

Управляет жизненным циклом всех voxel navigation meshes:
- подписка на события появления/закрытия voxel maps;
- сбор важных update positions;
- marking, addition/removal и обновление dirty navmesh cells;
- удаление дальних high-level groups;
- поиск ближайшего navigation primitive.

Это scheduler/navigation manager, а не генератор surface geometry.

## G. Что следует из разделения

1. Один storage выдаёт данные трём разным геометрическим системам: render surface, collision geometry и navigation mesh.
2. Каждая система имеет собственные cell size, cache, priorities и invalidation lifecycle.
3. Render LOD/morphing не должен менять physics truth.
4. Physics job не должен требовать GPU buffers.
5. Navigation должен сшивать топологию через cell boundaries, а не использовать render batches.
6. При изменении Content может быть нужно перестроить все три derived systems, но каждая инвалидирует собственный минимальный диапазон.
7. Для RimClone у каждой из них нужен отдельный revision/version key и собственный memory budget.

## H. Native mesher — boundary to the closed binary

В source snapshot MyDualContouringMesher является orchestration layer: он читает bounded Content/Material, подготавливает halo и вызывает native IsoMesher. C# source не содержит тело native surface solver.

Дополнительная публичная реконструкция [ABI и повторного использования](space-engineers-native-iso-mesher.md) показывает SE1 exports:
- IsoMesher_Calculate(mesh, numSamples, content, material);
- IsoMesher_CalculateMaterials(mesh, numSamples, content, material, materialOverride);
- VrVoxelMesh_Create / Clear / Release;
- VrVoxelMesh_GetVertexCount / GetTriangleCount;
- VrVoxelMesh_GetMeshData для bulk copy positions, normals, materials, cells, color и triangles.

Это принципиально меняет оценку интеграции: существует узкая граница между CPU native mesher и внешним render backend. RimClone потенциально может использовать оригинальный mesher, получить геометрию в обычные CPU массивы и оставить Storage, cache, GPU lifetime и Stride/Raylib под собственным контролем.

Однако найденный архивный DLL — x86, а нужен Bin64 native build. Современная Bin64 пара существует в установленной игре; ABI нужно подтвердить именно на ней. Публичная проверка standalone VrPlanetShape не доказывает, что IsoMesher не зависит от engine-specific setup. До успешного отдельного probe нативный reuse остаётся перспективным, но непроверенным вариантом.

