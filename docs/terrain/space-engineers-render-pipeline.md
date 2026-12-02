# Space Engineers 1 / VRage — как проходит рендер террейна

Этот документ — краткое прохождение active render path. Per-file технологии и полная архитектура находятся в [цельной модели террейна](space-engineers-terrain-model.md) и [разборе render/GPU файлов](space-engineers-render-files.md).

Версия источника та же: открытый архив SpaceEngineers (KeenSoftwareHouse), неактуальный коммерческий snapshot. Ссылки ведут на исходные файлы.

## 1. Главное отличие: рендер не строит весь мир в один меш

VRage использует clipmap. Камера определяет, какие render cells нужны на каждом LOD. Для каждой ячейки CPU готовит triangle mesh, а render thread создаёт render proxy и GPU buffers.

Один render cell — не один voxel. Внутри cell может быть много треугольников, несколько material batches и свои AABB/LOD metadata.

Storage остаётся независимым от камеры. Камера выбирает представление и область, которую следует держать в сцене; она не меняет исходные Content/Material данные.

## 2. Общая последовательность

<pre>
GAME / STORAGE
MyVoxelMap + MyStorageBase
      |
      | AddRenderObjects()
      v
MyRenderComponentVoxelMap
      |
      | MyRenderProxy.CreateClipmap(...)
      v
RENDER THREAD: CLIPMAP
MyClipmap / LodLevel
      |
      | camera + LOD + ranges + cached cells
      | RequestCollector.Submit()  (up to 100 requests / batch)
      v
GAME THREAD: REQUEST HANDLER
MyRenderComponentVoxelMap.OnCellRequest()
      |
      | MyPrecalcJobRender.Start()
      v
PRECALC SCHEDULER / WORKER
MyPrecalcComponent
      |
      | MyPrecalcJobRender.DoWork()
      v
SURFACE EXTRACTION
MyDualContouringMesher
      |
      | Storage.ReadRange(Content / Material / Occlusion)
      | VRage.Native.IsoMesher.Calculate()
      | CalculateMaterials()
      v
CPU RENDER CELL BUILD
MyRenderCellBuilder.BuildCell()
      |
      | MyClipmapCellBatch[] + metadata + AABB
      v
RENDER MESSAGE
MyRenderProxy.UpdateClipmapCell(...)
      |
      v
RENDER THREAD: CELL + GPU
MyClipmapHandler
  -> MyClipmapCellProxy
  -> MyMeshes.UpdateVoxelCell()
  -> vertex/index buffers
  -> MyVoxelRenderableComponent
      |
      v
GBuffer / Forward / Depth passes
</pre>

## 3. Регистрация voxel object

Файл: [MyRenderComponentVoxelMap.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Game/EntityComponents/Renders/MyRenderComponentVoxelMap.cs)

### AddRenderObjects()

1. Получает voxel drawable entity.
2. Вычисляет количество render cells на LOD0 из размера storage.
3. Строит world matrix карты.
4. Вызывает MyRenderProxy.CreateClipmap(...).
5. Передаёт ScaleGroup, world matrix, размер и flags Visible/CastShadows.

То есть game-side component регистрирует не готовый меш, а clipmap-объект, которому render thread будет запрашивать нужные surface cells.

### InvalidateRenderObjects() / UpdateCells()

Обновляют world transform уже существующего render object при перемещении/изменении transform сущности. Это не перестроение поверхности.

## 4. Clipmap: выбор видимых ячеек и LOD

Активные файлы находятся в VRage.Render, а не в Sources/VRage/Voxels. Последние содержат legacy-копию MyClipmap и partials, отсутствующую в compile list VRage.csproj.

Файлы:
- [MyClipmap.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/VRage.Render/Voxels/MyClipmap.cs)
- [MyClipmap.LodLevel.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/VRage.Render/Voxels/MyClipmap.LodLevel.cs)
- [MyClipmap.RequestCollector.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/VRage.Render/Voxels/MyClipmap.RequestCollector.cs)
- [MyClipmap.Update.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/VRage.Render/Voxels/MyClipmap.Update.cs)

### 4.1 16 уровней LOD

MyClipmap создаёт массив из MyCellCoord.MAX_LOD_COUNT уровней (16). У каждого LodLevel собственные:
- видимые/stored cell data;
- non-empty cell set;
- clipped-out cells;
- dither transitions;
- range вокруг камеры;
- state конкретных render cell.

Размер ячейки меняется по LOD через MyVoxelCoordSystems.RenderCellSizeInLodVoxels/RenderCellSizeInMeters.

### 4.2 Когда clipmap обновляется

MyClipmap.Update получает camera position, camera forward и far plane. Координаты камеры переводятся в local space clipmap. Обновление clipping запускается, когда:
- камера сдвинулась больше порога относительно текущей render-cell size;
- направление камеры заметно изменилось;
- storage/clipmap был инвалидирован.

При обычном обновлении проходят LOD-уровни от дальних к ближним, вычисляют camera-centered range для каждого LOD, удаляют больше не нужные cells и обновляют состояние тех, которые должны находиться в сцене. В этом открытом snapshot детальная per-cell проверка AABB через camera frustum внутри DoClipping закомментирована; фактически важны LOD range, clipmap bounds, pruning callback (storage intersection) и последующая scene culling. Поэтому нельзя описывать этот конкретный код как безусловную CPU frustum-проверку каждого render cell.

При изменениях (например, бурении) LOD0 получает повышенный приоритет на первом проходе: обновляется ближняя/детальная геометрия, а затем остальные уровни.

### 4.3 DoClipping и покрытие между LOD

LodLevel.DoClipping:
- проверяет, должен ли данный LOD быть видим на текущем расстоянии от центра;
- вычисляет near/far distance для scale group и LOD;
- ограничивает пространство размером clipmap;
- собирает cell coordinates в диапазоне;
- для видимых ячеек вызывает UnclipCell(...).

Затем UpdateCellsInScene проверяет отношения parent/child LOD:
- если все необходимые более детальные children уже загружены, более грубый parent можно убрать из сцены;
- если детальные siblings ещё не готовы, прежний более грубый уровень остаётся источником покрытия;
- не допускается ситуация, когда старый родитель удалён до того, как новая детализация готова.

Это механизм handoff/coverage между уровнями, а не обычный LOD switch только по distance.

### 4.4 Плавное появление

LodLevel поддерживает Dithering:
- время перехода в snapshot — 1.5 секунды;
- новый cell постепенно появляется;
- старый cell постепенно исчезает;
- при обратном изменении состояния переход может отменяться/разворачиваться.

Это нужно для уменьшения визуального скачка при смене LOD/coverage.

### 4.5 Кэш render cells

MyClipmap хранит CellsCache (Active clipmap CellsCache — LRU capacity 32768 (см. Sources/VRage.Render/Voxels/MyClipmap.Update.cs). Отдельный IsoMeshCache capacity 4096 объявлен в MyPrecalcJobRender, но UseIsoCache по умолчанию false.nder дополнительно объявлен IsoMeshCache с capacity 4096, но UseIsoCache по умолчанию false в рассмотренном файле. Его нельзя считать всегда включённой частью runtime.

### 4.6 RequestCollector

Файл: [MyClipmap.RequestCollector.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/VRage.Render/Voxels/MyClipmap.RequestCollector.cs)

- AddRequest(...) добавляет отсутствующую/invalid cell в unsent queue.
- Submit() отправляет не более MaxRequestPerBatch = 100 запросов за один batch.
- На время ожидания cell получает состояние Pending.
- RequestFulfilled(...) снимает ID из sent-request set.

Это ограничивает размер одной пачки сообщений между render и game сторонами.

## 5. Как запрос попадает в CPU mesher

Файл: [MyRenderComponentVoxelMap.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Game/EntityComponents/Renders/MyRenderComponentVoxelMap.cs)

### OnCellRequest(...)

Clipmap request приходит на game side и запускает MyPrecalcJobRender со следующими данными:
- Storage;
- ClipmapId;
- MyCellCoord (координата + LOD);
- WorkId;
- WorkTracker;
- Priority callback;
- DebugDraw callback.

### MyPrecalcJobRender.Start(...)

- выделяет job из object pool;
- регистрирует WorkId, если он ещё не выполняется;
- кладёт job в MyPrecalcComponent.

### MyPrecalcComponent

Файл: [MyPrecalcComponent.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/MyPrecalcComponent.cs)

Задачи сортируются по Priority; work items запускаются через Parallel scheduler, если включён MULTITHREADED. В этом source snapshot есть адаптация бюджета pre-calculation по количеству процессоров: 6 ms при <=2 CPU и 14 ms в остальных случаях.

Это историческая реализация на ParallelTasks. Для RimClone переносить её буквально не требуется: важно разделение render thread, game request handling и CPU geometry jobs.

## 6. Surface extraction: Dual Contouring

Файл: [MyDualContouringMesher.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/MyDualContouringMesher.cs)

### MyPrecalcJobRender.DoWork()

1. Вычисляет min/max voxel range render cell в координатах данного LOD.
2. Добавляет overlap между соседними ячейками, чтобы поверхность корректно стыковалась.
3. Сначала проверяет IsoMeshCache, если включён соответствующий режим.
4. Если mesh отсутствует, запускает IsoMesher.Precalc(storage, lod, min, max, ...).
5. При включённом LOD morphing может запросить ещё mesh следующего, более грубого LOD.
6. Передаёт high/low meshes в MyRenderCellBuilder.BuildCell(...).

### MyDualContouringMesher.Precalc(...)

- дополнительно расширяет диапазон на sample для нормалей по краям;
- читает Content через Storage.ReadRange;
- получает флаги EmptyContent/FullContent и отбрасывает диапазоны без изоповерхности;
- передаёт массивы Content/Material в native VRage.Native.IsoMesher.Calculate;
- затем отдельно читает Material и, при необходимости, Occlusion;
- вызывает native CalculateMaterials и Finish;
- возвращает MyIsoMesh с позициями, нормалями, material IDs, cell coordinates, ambient и triangles.

**Важно:** алгоритм Dual Contouring внутри VRage.Native.IsoMesher находится за native boundary. C# исходники достоверно показывают contract и этапы, но не все внутренние детали QEF/вычисления вершин.

### Что именно попадает в MyIsoMesh

- Positions — координаты вершин;
- Normals — нормали;
- Materials — привязка материала к вершине;
- Cells — voxel cell, из которой получена вершина;
- Ambient — коэффициент ambient/occlusion;
- Triangles — индексы треугольников.

Геометрия — треугольная изоповерхность, не набор видимых граней воксельных кубиков.

## 7. Подготовка mesh для render cell

Файл: [MyRenderCellBuilder.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/MyRenderCellBuilder.cs)

### BuildCell(...)

Вход:
- high-resolution MyIsoMesh;
- optional low-resolution MyIsoMesh;
- параметры запроса cell;
- список выходных batches.

Работа:
1. Переводит high mesh vertices в render vertex representation.
2. Если передан low mesh, использует его как target для morphing high mesh.
3. Сопоставляет high vertices с ближайшими low vertices; target position/normal/material/ambient становится morph target.
4. Рассчитывает AABB, учитывая и текущие и morph positions.
5. Проходит triangles и группирует их по набору материалов.
6. Создаёт batches и записывает индексы.

В рассматриваемом коде поиск ближайшей low-LOD вершины реализован прямым сравнением high vertices со списком low vertices; более быстрый spatial-grid вариант присутствует рядом, но соответствующий фрагмент закомментирован. Это заметное место для отдельного performance-аудита, а не обязательный шаблон для RimClone.

### Single-material batch

- Для треугольника с одним и тем же материалом на всех вершинах используется SingleMaterialHelper.
- VertexInBatchLookup не позволяет повторно добавлять одну исходную вершину в ту же batch.
- Triangles формируются индексами.
- Максимум — ushort.MaxValue vertices на batch; внутренний stop threshold немного ниже для безопасного завершения текущего треугольника.
- Лимит вспомогательного index array — 100000 элементов.

### Multi-material batch

- Для triangle, где вершины или morph targets используют несколько материалов, выбирается material triple.
- Материалы кодируются в packed per-vertex info.
- В данной ветке формат поддерживает material IDs до 255.
- Мульти-material path добавляет vertices по треугольникам без такого же повторного использования vertex indices, как single-material path.

Результат: MyClipmapCellBatch[] плюс MyClipmapCellMeshMetadata с LOD, position offset/scale, bounds и batch count.

## 8. Передача готовой геометрии на render thread

Файл: [MyPrecalcJobRender.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/MyPrecalcJobRender.cs)

### OnComplete()

Когда CPU job закончился:
- проверяет, что render component загружен, job не отменён и storage доступен;
- если job valid — вызывает MyRenderProxy.UpdateClipmapCell(clipmapId, metadata, batches);
- если результат был инвалидирован во время расчёта, job перезапускается;
- освобождает/возвращает job в object pool;
- снимает WorkId с tracker.

Это означает, что старый/невалидный расчёт не должен становиться последней версией геометрии в clipmap.

## 9. Render thread: render cell actor и GPU buffers

Файлы:
- [MyClipmapHandler.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/VRage.Render11/GeometryStage/MyClipmapHandler.cs)
- [MyClipmapCellProxy.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/VRage.Render11/GeometryStage/MyClipmapCellProxy.cs)
- [MyMeshes.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/VRage.Render11/GeometryStage/Geometry/MyMeshes.cs)
- [MyVoxelRenderableComponent.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/VRage.Render11/GeometryStage/Actor/Components/MyVoxelRenderableComponent.cs)

### 9.1 MyClipmapHandler

- CreateCell(...) — создаёт cell proxy для координаты/LOD.
- UpdateMesh(...) — передаёт message с mesh batches.
- AddToScene/RemoveFromScene — включает/выключает cell в render scene.
- DeleteCell(...) — удаляет actor/mesh resources.
- UpdateQueued() — обновляет clipmaps в render thread.

### 9.2 MyClipmapCellProxy

Хранит:
- actor;
- MeshId;
- LOD;
- transform;
- voxel scale/translation;
- local AABB.

При UpdateMesh(...) вызывает MyMeshes.UpdateVoxelCell(...), принимает metadata, обновляет transform/AABB и помечает actor dirty.

### 9.3 MyMeshes.UpdateVoxelCell(...)

- обновляет global voxel material constant buffer для материалов из batches;
- схлопывает соседние batches одного типа single/multi-material;
- пересчитывает суммарные vertex/index counts;
- при vertex count <= 65535 использует 16-bit indices, иначе 32-bit;
- объединяет batches в vertex streams и index stream;
- сохраняет batch/material metadata;
- вызывает MoveData(...).

### 9.4 Реальный GPU upload

В MyMeshes.MoveData(...) старые buffers данной LOD cell освобождаются, затем создаются новые:
- VB0 — voxel vertex stream;
- VB1 — normal stream;
- IB — index buffer.

Для этих ресурсов передаётся ResourceUsage.Immutable. То есть обновление существующей cell в этой реализации — это replacement buffers, а не in-place редактирование старых буферов.

При выгрузке cell MyMeshes.UnloadVoxelCell освобождает GPU buffers; при повторной загрузке ReloadVoxelCell может создать их снова из сохранённого MyMeshRawData. Это отдельно от CPU LRU cache clipmap.

## 10. Как GPU рисует cell

MyVoxelRenderableComponent переводит cell mesh в render proxies:

- RebuildLodProxy(...) создаёт draw proxies для частей mesh;
- CreateRenderableProxyForPart(...) задаёт draw technique для single/multi-material;
- назначает shader flags USE_VOXEL_DATA и DITHERED;
- задаёт voxel offset, scale и текущий LOD;
- создаёт submesh для GBuffer/Forward passes;
- отдельный proxy используется для depth;
- AddToRenderables / MoveRenderableAABB добавляет объект в пространственное culling tree.

Далее cell участвует в обычных render passes движка. Видеокарта получает индексированную треугольную геометрию, выполняет vertex transform, материал/текстурные выборки и rasterization. Clipmap range selection, optional pruning и scene culling позволяют не пересматривать каждый triangle на CPU каждый кадр. Не следует приписывать этой версии активную per-cell frustum AABB test: соответствующий фрагмент в DoClipping закомментирован.

## 11. Что происходит после редактирования мира

Файл: [MyRenderComponentVoxelMap.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Game/EntityComponents/Renders/MyRenderComponentVoxelMap.cs)

Цепочка:

1. Brush/operation вызывает Storage.WriteRange.
2. MyStorageBase публикует RangeChanged с min/max и типами изменившихся данных.
3. MyRenderComponentVoxelMap.InvalidateRange расширяет изменённую область на mesher invalidation margin + дополнительный sample.
4. Координаты переводятся в LOD0 render cell coordinates.
5. MyRenderProxy.InvalidateClipmapRange помечает render cells невалидными.
6. Для всех LOD вычисляются соответствующие parent ranges; render work tracker инвалидирует соответствующие jobs.
7. Clipmap запрашивает новые версии нужных cells.
8. Они снова проходят CPU meshing → batching → message → GPU buffers.

Расширение диапазона нужно, потому что mesh/normal вычисления и overlap ячеек используют данные рядом с исходной областью правки.

Отдельно MyVoxelGeometry.storage_RangeChanged инвалидирует LOD0 geometry-cell cache для physics/raycasts. Это другой кэш и другой размер cell.

## 12. Что нужно воспроизвести в RimClone

1. Storage — единственный источник истины; Mesh — производный кэш.
2. Storage/provider API должен отвечать за Content/Material на native и coarse LOD.
3. Изменение storage возвращает точный dirty bounds.
4. Mesher получает только ограниченный диапазон + border samples.
5. Готовый render cell имеет revision/hash, AABB, vertex/index payload и материал.
6. Clipmap/streamer выбирает, какие LOD cells держать в сцене.
7. Parent cell не исчезает до готовности требуемых children.
8. CPU mesh cache и GPU buffer cache должны иметь byte budgets.
9. Неизменившаяся cell не должна повторно загружаться в GPU.
10. Stride должен получать уже собранные triangle mesh packets, а не сам разбирать voxel storage.

## 13. Практические замечания для переноса

- В исходном коде render cells, physics geometry cells и storage leaves — разные сущности. Не следует унифицировать их размер.
- В исходном коде материализация и GPU upload разделены: worker job не создаёт GPU buffers.
- В native mesher есть дополнительные border samples; если убрать halo, появятся швы и неверные нормали.
- LOD morphing — дополнительный quality path, а не условие корректности storage.
- В inspected MyMeshes implementation при замене cell GPU buffers пере-создаются как immutable; RimClone может улучшить жизненный цикл ресурсами постоянного page allocator, но это будет собственное решение, а не буквальное повторение VRage.
- Clipmap CellsCache не означает, что вся геометрия мира постоянно находится в VRAM: cell может быть снята со сцены и её GPU buffers выгружены, при этом metadata/raw mesh data остаются в cache. Не путай этот LRU (32768) с IsoMeshCache (4096, выключен по умолчанию).
