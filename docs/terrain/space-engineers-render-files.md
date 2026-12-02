# Per-file разбор: active clipmap, render messages и GPU renderer

В этом документе описана именно активная render implementation открытого source snapshot. Детальный per-file разбор HLSL triplanar materials и Depth/GBuffer/Forward shader stages вынесен в [отдельный shader документ](space-engineers-voxel-shaders.md). Важно: в архиве есть старые одноимённые MyClipmap files под Sources/VRage/Voxels. Они не включены в Sources/VRage/VRage.csproj; компилируемая clipmap implementation расположена под Sources/VRage.Render/Voxels и имеет namespace VRageRender.Voxels.

## A. Game-side render owner

### 1. Sources/Sandbox.Game/Game/EntityComponents/Renders/MyRenderComponentVoxelMap.cs

Компонент, который связывает voxel entity с рендерером. Он не хранит triangles и не строит меш. Его задача:
- получить IMyVoxelDrawable storage owner;
- создать clipmap render object через MyRenderProxy.CreateClipmap;
- обновить world transform render object;
- преобразовать Storage.RangeChanged bounds в render-cell ranges;
- отправить InvalidateClipmapRange для LOD0 coverage;
- инвалидировать work tracker по соответствующим cell IDs на всех LOD;
- обработать RequireClipmapCell и запустить MyPrecalcJobRender;
- отменить cell requests, если clipmap больше не нуждается в них.

При изменении terrain bounds компонент расширяет dirty range на mesher invalidation margin и дополнительный sample, затем переводит voxel coords в render cell coords. Это нужно, потому что нормали и поверхность используют halo samples за пределами точного brush bounds.

### 2. Sources/Sandbox.Game/Game/EntityComponents/Renders/MyRenderComponentPlanet.cs

Наследует MyRenderComponentVoxelMap: solid planet surface проходит через ту же 3D terrain clipmap систему, что и обычная voxel map.

Дополнительные render objects:
- atmosphere shell;
- planet surface/atmosphere shader entities;
- shadow helper sphere;
- cloud layers;
- cloud fog state.

Planet clipmap дополнительно передаёт planet position/radius, atmosphere settings, spherize-with-distance и pruning callback. Pruning callback может спрашивать storage, пересекает ли конкретный render-cell bounds базовую планетную форму. Atmosphere/clouds — отдельные render objects и не являются частями terrain triangle mesh.

## B. Render clipmap core — active VRage.Render implementation

### 3. Sources/VRage.Render/Voxels/MyClipmap.cs

Корневой объект clipmap одной voxel entity.

Он хранит:
- render object ID и scale group;
- world/inverse world transform;
- storage dimensions в LOD0 render cells;
- массив LodLevel для всех clipmap LOD;
- RequestCollector;
- cell handler abstraction;
- camera position/orientation history;
- cache/pruning/transition state.

Clipmap переводит camera transform в local space, решает, когда нужно обновить clipping ranges, управляет LOD passes и координирует cell requests. InvalidateRange преобразует LOD0 range в соответствующие bounds каждого LOD. UpdateCell принимает готовый mesh message, передаёт его нужному LodLevel и подтверждает выполненный request.

Этот файл — управляющий объект покрытия поверхности по камере. Он не вычисляет triangle geometry: это делает game-side mesher job.

### 4. Sources/VRage.Render/Voxels/MyClipmap.LodLevel.cs

Реализует состояние ячеек одного LOD.

Держит отдельные maps:
- stored cell data;
- non-empty cells;
- clipped cells;
- blending/dithering transitions.

Состояние cell включает Invalid, Pending, Loaded; есть признаки InScene, WasLoaded, ReadyInClipmap, ClippedOut, HighPriority.

Ключевая технология — безопасный parent/child handoff:
- coarse parent остаётся доступным, пока необходимые более подробные child cells не загружены;
- когда children готовы, parent может уйти из сцены;
- если детализация не готова, более грубая поверхность продолжает закрывать область;
- sibling coverage проверяет целостность группы child cells;
- dither transitions сглаживают появление/исчезновение геометрии.

DoClipping формирует camera-centered range по far/near limits текущего LOD, пересекает его с границами clipmap и вызывает UnclipCell. Storage pruning может отсечь пустую область. Per-cell frustum AABB test в рассматриваемом архивном коде закомментирован, так что его нельзя считать активным шагом этого алгоритма.

### 5. Sources/VRage.Render/Voxels/MyClipmap.RequestCollector.cs

Очередь запросов новых/невалидных clipmap cells. Она:
- принимает request из LodLevel;
- помечает cell как Pending;
- отправляет RequireClipmapCell через output direction render proxy;
- ограничивает один request batch 100 cells;
- держит sent request IDs до ответа UpdateClipmapCell.

Это backpressure между render scheduler и game-side CPU meshing. Clipmap не отправляет тысячи задач без ограничения за один update.

### 6. Sources/VRage.Render/Voxels/MyClipmap.Update.cs

Глобальный scheduler clipmaps и clipmap cell cache.

В active source snapshot:
- CellsCache — LRU capacity 32768;
- LOD visibility ranges загружаются из render quality profiles и разделяются по scale group;
- near clipmaps и активный dithering обновляются чаще;
- update cadence распределяется на 1/3/25/60 frames по distance buckets;
- используется priority heap update queue;
- общий update count ограничивается долей от размера очереди.

**Не путать кэши:** MyPrecalcJobRender объявляет отдельный IsoMeshCache capacity 4096, но UseIsoCache в этом snapshot по умолчанию false. Active clipmap CellsCache имеет capacity 32768.

## C. Render cell abstraction и batch data

### 7. Sources/VRage/Voxels/MyClipmapCellBatch.cs

Пакет triangles для одной render cell/material group:
- packed voxel vertex array;
- uint index array;
- до трёх material IDs.

Это CPU-side transport data между builder и renderer. Batch может быть single material или multi-material triangle set.

### 8. Sources/VRage/Voxels/IMyClipmapCell.cs

Абстракция cell объекта на стороне рендерера: UpdateMesh, UpdateWorldMatrix, SetDithering, IsValid. Clipmap manager зависит от контракта, а не от конкретного render actor implementation.

### 9. Sources/VRage/Voxels/IMyClipmapCellHandler.cs

Factory/lifecycle contract для render cells: CreateCell, DeleteCell, AddToScene, RemoveFromScene, UpdateMesh, GetTime. Active MyClipmapHandler реализует этот contract.

### 10. Sources/VRage.Render/Messages/MyRenderMessageCreateClipmap.cs

Game-to-render message для регистрации clipmap object. Передаёт ID, world matrix, size LOD0, scale group и planet-specific parameters/pruning callback. Создание clipmap асинхронно относительно game-side call.

### 11. Sources/VRage.Render/Messages/MyRenderMessageInvalidateClipmapRange.cs

Game-to-render message: сообщает clipmap ID и inclusive min/max cell координаты LOD0, которые необходимо признать невалидными.

### 12. Sources/VRage.Render/Messages/MyRenderMessageUpdateClipmapCell.cs

Game-to-render message с готовым render-cell mesh:
- clipmap ID;
- MyClipmapCellMeshMetadata: cell coordinate/LOD, position offset/scale, bounds и batch metadata;
- list of MyClipmapCellBatch.

Это готовый render payload; render thread не должен запускать storage meshing.

### 13. Sources/VRage.Render/Messages/OutputMessages/MyRenderMessageRequireClipmapCell.cs

Render-to-game output message. Clipmap сообщает game side, что ему нужна cell конкретного LOD/coordinate, и передаёт priority callback.

### 14. Sources/VRage.Render/Messages/OutputMessages/MyRenderMessageCancelClipmapCell.cs

Output message для отмены ранее ожидавшегося cell request, если render coverage больше не требует эту ячейку.

### 15. Sources/VRage.Render/Messages/OutputMessages/MyRenderMessageClipmapsReady.cs

Сигнал о завершении нужной порции clipmap setup/precache. Используется render orchestration, чтобы знать, когда запрошенные clipmaps достигли готового состояния.

### 16. Sources/VRage.Render/MyRenderProxy.cs

Транспортный фасад между game/client code и render thread. В нём:
- CreateClipmap формирует и отправляет CreateClipmap message;
- InvalidateClipmapRange отправляет dirty ranges;
- UpdateClipmapCell передаёт batches и metadata;
- RequireClipmapCell отправляет запрос в обратную очередь OutputQueue.

При UpdateClipmapCell list batches передаётся через swap в message pool, что уменьшает дополнительные копирования массивов/контейнеров. Proxy не является mesher или GPU resource manager.

## D. Render thread integration

### 17. Sources/VRage.Render11/Render/MyRender-MessageSwitch.cs

Active render-message dispatcher. Его voxel cases:
- CreateClipmap: создаёт MyClipmapHandler и регистрирует в MyClipmapFactory;
- UpdateClipmapCell: передаёт message в active clipmap;
- InvalidateClipmapRange: вызывает range invalidation.

Это точка, где game-side message становится действием render thread. Именно по этому switch видно, что active clipmap implementation использует VRageRender.MyClipmapHandler.

### 18. Sources/VRage.Render11/Render/MyRender-Messages.cs

Render update hook, в котором вызывается MyClipmapHandler.UpdateQueued. То есть camera-based clipmap scheduling выполняется в render thread lifecycle, а не в storage или simulation update как часть voxel write.

### 19. Sources/VRage.Render11/GeometryStage/MyClipmapFactory.cs

Хранит dictionary ClipmapId → MyClipmapHandler. Отвечает за удаление одной clipmap и очистку всех clipmaps. Это registry render-thread объектов, не кэш геометрии.

### 20. Sources/VRage.Render11/GeometryStage/MyClipmapHandler.cs

Адаптер между generic MyClipmap core и VRage.Render11 scene implementation.

Он:
- создаёт MyClipmapCellProxy для cell/LOD;
- передаёт mesh messages в proxy;
- включает/выключает cell в scene;
- удаляет render actor/resources;
- вызывает clipmap scheduler из render thread;
- передаёт current time для dithering.

Здесь generic cell lifecycle превращается в конкретные Render11 actors.

### 21. Sources/VRage.Render11/GeometryStage/MyClipmapCellProxy.cs

Concrete render cell object. Хранит actor, MeshId, LOD, transform, voxel scale/offset и local AABB.

При UpdateMesh вызывает MyMeshes.UpdateVoxelCell и обновляет actor matrix/bounds/render state. При SetVisibility cell попадает в сцену или временно выгружает GPU voxel buffers. При ReloadVoxelCell buffers могут быть восстановлены из CPU raw mesh data. При Unload уничтожается actor/mesh identity.

Этот proxy соединяет clipmap coverage state с render resource state.

### 22. Sources/VRage.Render11/GeometryStage/VoxelStreaming.cs

В открытом snapshot содержимое этого файла в основном закомментировано: старый/экспериментальный MyVoxelCellStreamer с camera query/occlusion query стадиями и TODO по обмену запросами. Его нельзя считать активной streaming implementation. Активный streaming path — MyClipmap + LodLevel + RequestCollector + MyClipmapHandler.

## E. CPU mesh batching

### 23. Sources/Sandbox.Game/Engine/Voxels/MyRenderCellBuilder.cs

Преобразует MyIsoMesh в render-cell batches.

Технология:
- собирает vertex attributes, включая high/low LOD morph targets;
- строит bounding box для фактических и morph positions;
- группирует triangles по material configuration;
- single-material batches используют vertex lookup и ushort indices;
- multi-material batches кодируют material triples в per-vertex metadata;
- закрывает batch при достижении vertex/index budget;
- выдаёт metadata для render thread.

В этом snapshot MAX_VERTICES_COUNT = ushort.MaxValue, а helper index budget = 100000. Это локальные лимиты batch builder; позднее MyMeshes может объединить batches и выбрать 16/32-bit общий index buffer.

## F. GPU resource and material model

### 24. Sources/VRage.Render11/GeometryStage/Geometry/MyMeshes.cs

Центральный runtime registry mesh resources. Для terrain cell:
- CreateVoxelCell создаёт mesh identity, coordinate и LOD;
- UpdateVoxelCell группирует/collapses batches и передаёт их в UpdateVoxelCellInternal;
- CalculateRequiredBufferCapacities считает общий vertex/index count;
- CombineBatchesToParts копирует vertex streams и корректирует индексы;
- FillMeshRawData сохраняет CPU-side vertex/index bytes;
- MoveData создаёт immutable GPU VB0/VB1/IB;
- UnloadVoxelCell освобождает GPU buffers;
- ReloadVoxelCell создаёт buffers из сохранённого raw data;
- RemoveVoxelCell удаляет identity, metadata, buffers и parts.

Важная точная особенность source snapshot: при обновлении уже существующей cell MoveData освобождает прежние GPU buffers и создаёт новые immutable buffers. При unload CPU raw data может остаться и использоваться для reload. Это не означает, что VRage никогда не переupload'ит геометрию. В RimClone следует улучшить это revision/hash cache и не трогать GPU resources, если mesh физически не изменился.

### 25. Sources/VRage.Render11/GeometryStage/Actor/Components/MyVoxelRenderableComponent.cs

Render component для voxel cell actor. На основе voxel mesh parts создаёт render proxies:
- single-material или multimaterial draw technique;
- voxel scale/offset и текущий LOD в object constants;
- shader flags USE_VOXEL_DATA и DITHERED;
- GBuffer/Forward submeshes;
- отдельный depth proxy;
- AABB insertion/update в scene renderables для culling.

То есть GPU cell становится обычным renderable actor, но с voxel-specific shader data and material selection.

### 26. Sources/VRage.Render11/GeometryStage/Materials/VoxelMaterial.cs

GPU-side описание voxel materials:
- material triples для multi-material batches;
- texture/detail resources;
- blend/detail parameters;
- foliage-related resources;
- mapping material configurations to shader/material proxies.

Это renderer-facing материализация, не источник spatial material IDs. IDs приходят из storage/mesher; этот файл определяет, как GPU интерпретирует их.

### 27. Sources/VRage.Render11/GeometryStage/Materials/MyVoxelMaterialsConstantBuffer.cs

Управляет GPU constant buffer, который содержит таблицу material parameters. Поддерживает проверку dirty entries, invalidation и обновление конкретной записи. Это глобальная таблица material properties, общая для terrain draw calls.

### 28. Sources/VRage.Render11/GeometryStage/RenderingPasses/MyDepthPass.cs

Записывает depth draw commands для render proxies. Voxel render component создаёт depth proxy, чтобы terrain участвовал в depth pass.

### 29. Sources/VRage.Render11/GeometryStage/RenderingPasses/MyGbufferPass.cs

Записывает GBuffer draw commands. Основной opaque terrain surface попадает сюда через voxel render proxies и single/multi material techniques.

### 30. Sources/VRage.Render11/GeometryStage/RenderingPasses/MyForwardPass.cs

Forward pass для материалов/частей, которые должны рисоваться forward path. Voxel render component создаёт соответствующие draw proxies.

### 31. Sources/VRage.Render11/GeometryStage/MyGeometryRenderer.cs

Оркестратор frame geometry rendering: подготавливает frame/cull query и отправляет готовые command lists на выполнение. Он не выбирает storage LOD и не строит voxel mesh.

### 32. Sources/VRage.Render11/GeometryStage/MyRenderingDispatcher.cs

Распределяет recording work по render workers и формирует command lists для render passes. Terrain proxies участвуют как часть обычной geometry scene pipeline.

## G. Active и legacy files — не перепутать

В архиве есть два набора файлов с названием MyClipmap:

- Sources/VRage.Render/Voxels/MyClipmap.cs, MyClipmap.LodLevel.cs, RequestCollector.cs, Update.cs — active implementation, namespace VRageRender.Voxels, включена в VRage.Render.csproj.
- Sources/VRage/Voxels/MyClipmap.cs и одноимённые partials/interfaces — legacy/uncompiled source snapshot. Они не входят в compile list Sources/VRage/VRage.csproj. Их интерфейсы отличаются, включая старые merge hooks.

Active Render11 path реализует IMyClipmapCellHandler в MyClipmapHandler и регистрирует instances через MyClipmapFactory. Это подтверждается voxel cases в MyRender-MessageSwitch.cs.

## H. Итоговый путь одного render cell

1. Active clipmap решает, что cell нужного LOD требуется.
2. RequestCollector отправляет RequireClipmapCell в game output queue.
3. MyRenderComponentVoxelMap запускает MyPrecalcJobRender.
4. IMyIsoMesher читает bounded Content/Material range и возвращает MyIsoMesh triangles.
5. MyRenderCellBuilder собирает batches, bounds и material metadata.
6. MyRenderProxy.UpdateClipmapCell отправляет результат render thread.
7. MyRender-MessageSwitch находит clipmap и обновляет LodLevel.
8. MyClipmapHandler/MyClipmapCellProxy создают или обновляют actor.
9. MyMeshes объединяет batches и создаёт GPU buffers.
10. MyVoxelRenderableComponent создаёт depth/GBuffer/forward proxies.
11. Обычная Render11 geometry pipeline рисует triangles.

Главный вывод: render cell — это уже готовый GPU-friendly пакет треугольников. Storage остаётся отделённым от render thread и не передаёт видеокарте сырые воксели.


## I. Active clipmap interfaces — exact compiled file paths

### 33. Sources/VRage.Render/Voxels/IMyClipmapCell.cs

Active interface used by the compiled VRageRender.Voxels clipmap. It defines mesh update, world matrix update, dithering and validity. This is the contract implemented by Render11 MyClipmapCellProxy.

### 34. Sources/VRage.Render/Voxels/IMyClipmapCellHandler.cs

Active render-side factory/lifecycle contract: create/delete cell, add/remove from scene, GetTime and UpdateMesh. Active implementation is MyClipmapHandler in VRage.Render11.

These are separate files from the legacy interfaces under Sources/VRage/Voxels, which are not part of the active compiled clipmap implementation.
