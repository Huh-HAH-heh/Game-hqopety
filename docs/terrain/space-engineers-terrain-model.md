# Space Engineers 1 / VRage — цельная модель террейна

> Архитектурная реконструкция по публичному исходному дереву KeenSoftwareHouse/SpaceEngineers. Она описывает архивный открытый snapshot, а не гарантирует идентичность более новым коммерческим версиям. Здесь объясняется технология каждого слоя и взаимодействие слоёв; это не каталог имён методов.

## 0. Что представляет собой террейн VRage

Террейн — **процедурный или загруженный источник объёмных данных + редактируемый разреженный overlay + несколько независимых производных представлений**.

Это не одна воксельная карта, из которой каждый кадр создаётся меш. В системе есть разные пространственные структуры:

| Структура | Размер в открытом исходнике | Назначение |
|---|---:|---|
| Storage macro octree | от корня до leaf | Экономное описание объёма, provider-backed регионы и локальные правки |
| Editable micro octree leaf | 16³ samples | Компактное редактируемое представление части объёма |
| Storage write-cache chunk | 8³ samples | Буферизация и группировка операций записи |
| Geometry cell | 8³ samples | CPU-треугольники для raycast, пересечений и физической подготовки |
| Render cell | 32 samples на сторону в LOD 0–4; 16 в LOD 5+ | Ячейка поверхности, которую запрашивает camera clipmap |
| Planet environment cell | отдельная 2D clipmap-сетка | Растительность, объекты поверхности и сектора окружения |

Эти структуры нельзя свести к одному «чанку»: у них разные адреса, размеры, бюджеты и жизненные циклы.

### Фактические параметры source snapshot

- Базовый voxel pitch: 1 метр.
- Content: byte, 0 = пусто, 255 = полностью заполнено, iso level = 127.
- Material index: byte, 255 = NULL_MATERIAL.
- Geometry cell: 8³ samples.
- Editable octree leaf: 16³ samples.
- Clipmap: 16 LOD уровней.
- Render cell: shift 5 на LOD 0–4 (32 LOD samples), shift 4 начиная с LOD 5. Удвоение физического размера sample на следующем LOD компенсирует уменьшение числа samples в cell.

Источники: Sources/VRage/Voxels/MyVoxelConstants.cs, MyVoxelCoordSystems.cs, MyCellCoord.cs; Sources/Sandbox.Game/Engine/Voxels/Storage/MyOctreeStorage.cs.

## 1. Базовый мир создаётся двумя разными способами

IMyStorageDataProvider — контракт, через который storage получает базовые Content и Material. Provider отвечает на bounded range запросы, в том числе на разных LOD, и выполняет пространственные проверки. Это read-only источник исходной формы, а не редактируемая база. Локальные изменения фиксируются отдельно в MyOctreeStorage.

### 1.1 Астероид: CSG + signed distance + macro/detail noise

Цепочка:

MyCompositeShapes
→ MyCompositeShapeGeneratedData
→ MyCompositeShapeProvider
→ MyOctreeStorage
→ локальные editable leaves.

Генератор с seed создаёт набор описаний, а не полный массив вокселей:
- FilledShapes — формы, из которых складывается твёрдый объём;
- RemovedShapes — формы, вычитаемые из объёма;
- MacroModule — крупномасштабная деформация;
- DetailModule — мелкая деформация;
- Deposits — области руды/материалов;
- DefaultMaterial — базовый материал.

MyCompositeShapeProvider.ReadContentRange сначала ограничивает запрос AABB и bounding sphere с учётом LOD. Затем каждая фигура классифицирует запрос через Contains: полностью снаружи, внутри или пересекает её.

Отсюда ранние выходы:
- если область целиком вырезана — заполнить её нулями;
- если она не пересекает заполненные формы — заполнить нулями;
- если область целиком внутри заполнения и не затронута вычитанием — заполнить 255;
- только граничные области требуют вычислять поле по samples.

Для граничных samples:
- расстояние до объединения заполненных форм — минимум SignedDistance всех filled shapes;
- расстояние до объединения вырезов — минимум SignedDistance всех removed shapes;
- итоговое поле — max(distFill, -distRemoved).

Нормализованное расстояние переводится в byte Content 0..255. Shape может получать macro- и detail-модуляцию шума. Поэтому сложный астероид можно описать seed + параметрами генератора + несколькими формами и noise modules; реальные byte samples вычисляются при запросе storage, mesher или physics.

Material рассчитывается отдельно. Если deposits не задевают область, она заполняется DefaultMaterial. Иначе материал выбирается по попаданию samples в deposit shapes.

**Это самый близкий к твоей задаче пример:** сложная 3D-форма получается из малого описания математических объектов и noise modules, а не из заранее сохранённого массива треугольников.

Файлы: Game/World/Generator/MyCompositeShapeProvider.cs, MyCompositeShapes.cs, MyCompositeShapeOreDeposit.cs; Engine/Voxels/Storage/MyCsgShapeBase.cs, MyCsgBox.cs, MyCsgShapeSphere.cs, MyCsgShapeCapsule.cs, MyCsgShapeTorus.cs.

### 1.2 Планета: сфера + six-face height cubemap + правила материалов

Цепочка:

MyWorldGenerator.Planet
→ MyPlanet
→ MyPlanetStorageProvider
→ MyPlanetShapeProvider + MyPlanetMaterialProvider
→ MyOctreeStorage
→ локальные editable leaves.

В открытом snapshot базовая планета строится иначе, чем астероид:
- задаётся радиус, seed и MyPlanetGeneratorDefinition;
- шесть граней cubemap содержат высотную информацию;
- направление точки выбирает cube face и двумерные координаты на нём;
- ShapeProvider интерполирует высоту относительно базового радиуса и получает signed-distance-подобное значение;
- detail modulation добавляет локальный рельеф;
- MaterialProvider независимо разрешает материал, биом, руду и occlusion.

Cubemap состоит из шести граней с согласованными border samples: это предотвращает разрыв высоты на рёбрах между гранями. У height map есть pruning tree с min/max диапазонами; запрос вне высотного интервала участка можно отсеять без подробной выборки.

MyPlanetMaterialProvider — отдельная система правил поверхности. Она использует altitude, latitude, longitude, slope, biome maps, material maps, ore maps и material layers. ReadOcclusion тоже находится здесь. В рассмотренном MyOctreeStorage нет третьего равноправного octree для Occlusion.

**Критически важно:** исходная планетная поверхность в этом snapshot — главным образом heightfield на сфере, а не полностью произвольное 3D-поле по всему телу планеты. Тоннели, полости и локальные произвольные изменения возникают в editable overlay storage. Нельзя приписывать планетному provider генерацию полноценного 3D cave volume, которой не видно в этих файлах.

Файлы: Engine/Voxels/Planet/MyPlanetStorageProvider.cs, MyPlanetShapeProvider.cs, MyPlanetMaterialProvider.cs, MyPlanetMaterialProvider.Tree.cs, MyPlanetCubemaps.cs, MyHeightCubemap.cs, MyCubemapHelpers.cs; Game/Entities/Planet/MyPlanet.cs.

## 2. Единая модель хранения: provider beneath, octree overlay above

Оба базовых provider работают через MyOctreeStorage. Это центральный слой, объединяющий процедурную основу и локальные правки.

### 2.1. Каналы хранения независимы

MyOctreeStorage держит отдельные структуры:
- Content: macro nodes + leaves;
- Material: macro nodes + leaves.

Можно менять плотность, не переписывая материал, и красить поверхность без изменения формы.

Occlusion присутствует как тип запроса MyStorageData, но в рассматриваемом storage нет отдельной пары octree node/leaf коллекций для Occlusion. Для планеты этот канал вычисляется через MyPlanetMaterialProvider. Gameplay Flags, temperature, ownership, biome override и подобные значения — расширения RimClone, а не нативный третий октодеревянный канал VRage.

### 2.2. Макроузел октодерева

MyOctreeNode описывает восемь дочерних областей:
- ChildMask — 8-битная маска наличия дочернего узла;
- Data[8] — byte summary каждой дочерней области.

Если дочерняя область однородна, её дерево не нужно: parent хранит одно значение. Если область уточняется — выделяется child node. Когда редактирование снова делает регион однородным, child удаляется, а значение сохраняется в parent.

Фильтры зависят от канала:
- ContentFilter — SignedDistanceFilterInternal. Он учитывает значение относительно изоповерхности и масштаб LOD; на верхних уровнях этот snapshot упрощает фильтр до среднего байтового значения.
- MaterialFilter — HistogramFilterInternal, выбирающий наиболее частый ненулевой material ID.
- IsoSurfaceFilterInternal существует отдельно, но не назначен ContentFilter в static constructor этого файла.

Нельзя описывать VRage как октодерево, которое просто усредняет все значения: у Content и Material разные правила редукции.

### 2.3. Macro octree и 16³ editable leaf

MyOctreeStorage.LeafLodCount = 4, значит editable leaf содержит 16 samples на сторону.

Лист бывает двух принципиально разных типов:

- MyProviderLeaf — read-only ссылка на участок provider; он не хранит развёрнутую матрицу samples.
- MyMicroOctreeLeaf — локальный редактируемый sparse octree. Внутри него MySparseOctree хранит уточнения 16³ области.

При первой записи поверх provider-backed области macro tree дробит только путь к изменяемому leaf. Соседние регионы остаются provider leaves. Если запись затрагивает не весь leaf, исходные данные этого leaf считываются у provider, чтобы сохранить нетронутые samples. Создаётся editable micro leaf и применяется запись. Если leaf становится однородным, его можно убрать и вернуть значение родителю.

### 2.4. Отдельный 8³ write cache

MyStorageBase.Cache.cs содержит VoxelChunk 8³. Это отдельная write-cache технология, а не ещё один вид основного octree leaf:
- хранит dense Content и Material byte arrays;
- отмечает Cached и Dirty каналы;
- хранит HitCount и LOD summaries;
- имеет pending write queue, age queue и spatial AABB tree;
- группирует записи и откладывает их до WritePending;
- чтение может накладывать dirty cache поверх базового storage.

Итого: 16³ editable leaf, 8³ write-cache chunk, 8³ geometry cell и render cell выполняют разные задачи.

### 2.5. Координаты и временный буфер

MyCellCoord упаковывает LOD и XYZ в 32/64-bit ID. Эти ключи используют octree, geometry cache, render clipmap и work trackers.

MyVoxelCoordSystems переводит world/local ↔ voxel, geometry cell и render cell. Размеры и сдвиги у этих систем различаются.

MyStorageData — временный buffer диапазонного запроса:
- отдельные byte channels Content/Material/Occlusion;
- X-fastest linear addressing;
- resize с запасом по capacity;
- ContainsIsoSurface и block fill helpers;
- MortonEnumerator для последовательности построения micro octree.

MyStorageBase предоставляет общие ReadRange/WriteRange, load/save, compressed save, Pin/Unpin/Close, синхронизацию и RangeChanged event. MyVoxelOperationsSessionComponent обслуживает отложенную запись и flush cache.

## 3. Чтение: единый API — много реализаций

Все потребители читают диапазоны через storage API, а не обходят внутренности октодерева напрямую:

1. Потребитель задаёт min/max координаты и LOD.
2. MyStorageBase.ReadRange проверяет write cache и синхронизацию.
3. MyOctreeStorage.ReadRangeInternal отдельно проходит Content и Material.
4. Provider leaf делегирует запрос IMyStorageDataProvider.
5. Editable leaf читает локальный MySparseOctree.
6. Coarse LOD использует summaries, не разворачивая native data.
7. Результат попадает в MyStorageData.

Storage не знает о GPU и не обязан строить треугольники. Physics, rendering, navigation и brush tools — независимые потребители одного API.

## 4. Редактирование меняет данные, а не меш

MyVoxelBase и MyVoxelGenerator реализуют игровые операции Cut, Fill, Paint, Sphere, Capsule, Box, Ramp, Ellipsoid. Game brush shapes и procedural CSG shapes — разные системы:
- CSG shapes описывают базовый procedural world и deformation;
- игровые brush shapes описывают конкретную операцию изменения storage.

Cut меняет Content; Fill меняет Content и Material; Paint меняет только Material. Операция переводит shape в voxel coordinates, вычисляет bounds, читает нужные каналы, меняет ограниченный диапазон и делает WriteRange. Затем Storage.RangeChanged уведомляет всех потребителей.

После RangeChanged независимо инвалидируются render clipmap cells, CPU triangle geometry cache, physics shapes, voxel navigation mesh и связанные игровые системы.

Инвариант: **storage — источник истины; все геометрические структуры — производные кэши**.

## 5. Получение треугольной поверхности

В MyPerGameSettings.cs default mesher выбран как MyDualContouringMesher; MyMarchingCubesMesher оставлен альтернативой.

IMyIsoMesher принимает storage, LOD и bounded range. MyIsoMesh содержит Positions, Normals, Materials, Cells, Ambient, Triangles, PositionScale/Offset и cell bounds.

### 5.1. Dual Contouring

MyDualContouringMesher:
1. расширяет диапазон samples для нормалей и overlap соседних mesh cells;
2. читает Content;
3. отбрасывает EmptyContent/FullContent и range без iso crossing;
4. передаёт Content/Material buffers в VRage.Native.IsoMesher.Calculate;
5. отдельно считывает surface materials и при необходимости occlusion;
6. вызывает CalculateMaterials и Finish;
7. возвращает normalized vertices, normals, materials, ambient и triangle indices.

Native VRage.Native.IsoMesher не раскрыт в C# archive. Из wrapper достоверны входы, стадийность и выходной формат, но не все внутренние детали QEF/solver.

### 5.1.1. Native ABI и возможность повторного использования

C#-обвязка — не сам алгоритм: она вызывает exports нативной VRage.Native.dll. Публичный SE1 C++ forwarder показывает IsoMesher_Calculate / IsoMesher_CalculateMaterials, native mesh lifecycle VrVoxelMesh_Create/Clear/Release и bulk extraction VrVoxelMesh_GetMeshData. Это позволяет рассматривать native mesher отдельно от VRage renderer: его результат можно скопировать в свои CPU arrays и передать Raylib/Stride.

Старый официальный source snapshot содержит только x86 DLL, но современная SE1 установка поставляет Bin64/VRage.Native.dll и Bin64/VRage.NativeWrapper.dll. Внешний проект DeepEngineers уже вызывает часть native planet API из 64-bit процесса без запуска игры; для IsoMesher ещё нужен собственный probe.

Подробный разбор ABI, layout выходных буферов, версионных оговорок и плана изолированного теста: [Native IsoMesher — ABI и повторное использование](space-engineers-native-iso-mesher.md). Не смешивать старый SE1 wrapper и более поздние decompiled VRage API: их object lifecycle и сигнатуры могут различаться.

### 5.2. Marching Cubes — альтернативный путь

MyMarchingCubesMesher виден в C#:
- читает восемь углов каждого cube;
- строит cube index сравнением Content с iso level 127;
- использует EdgeTable/TriangleTable;
- интерполирует пересечения по рёбрам;
- считает нормали через изменения Content;
- использует временный voxel/edge cache;
- собирает тот же MyIsoMesh.

Это классический Marching Cubes путь, но не default mesher этого source snapshot.

## 6. Независимые CPU-геометрии

### 6.1. MyVoxelGeometry — raycast/intersection cache

Использует 8³ geometry cells. Для line/sphere intersection определяет потенциально затронутые cells, запрашивает или строит их MyIsoMesh, конвертирует в CellData и строит triangle octree для быстрых тестов.

Кэш держит наиболее подробный LOD0 для physics/raycasts и отдельно инвалидируется по Storage.RangeChanged. Это не render clipmap и не GPU mesh cache.

### 6.2. MyVoxelPhysicsBody — Havok geometry

Отдельно строит Havok HkGeometry/HkShape из локальных surface triangles. Выбирает physics cells, batch-updates, prefetch/prediction и отбрасывает ненужные collision shapes. Физическая форма не является GPU mesh и имеет свой жизненный цикл.

### 6.3. Navigation

MyVoxelNavigationMesh получает triangles/cells в навигационные примитивы. Dirty bounds ставятся в очередь, navmesh cells постепенно добавляются/удаляются, затем поддерживается high-level связность и поиск пути. Navigation не использует GPU vertex/index buffers.

## 7. Render clipmap — отдельный слой поверх storage

Рендер не строит весь мир в один mesh. Render clipmap выбирает render cells на нескольких LOD вокруг камеры.

### 7.1. Регистрация объекта и разделение потоков

MyRenderComponentVoxelMap.AddRenderObjects посылает CreateClipmap с transform, размером и scale group. Render thread создаёт MyClipmapHandler и active VRageRender.Voxels.MyClipmap.

Дальше есть два направления сообщений:
- Game → Render: CreateClipmap, InvalidateClipmapRange, UpdateClipmapCell.
- Render → Game: RequireClipmapCell, CancelClipmapCell, ClipmapsReady.

Render clipmap запрашивает cell у game thread. MyRenderComponentVoxelMap.OnCellRequest запускает MyPrecalcJobRender; job читает storage, строит triangles, а потом возвращает batches render thread. Render thread не читает octree напрямую.

### 7.2. Camera coverage и LOD handoff

MyClipmap создаёт 16 LodLevel. Каждый уровень хранит состояние render cells: Invalid, Pending, Loaded, clipped/non-empty/in-scene, а также состояние transitions.

DoClipping вычисляет camera-centered near/far ranges для LOD и scale group. Pruning callback может отклонять области по пересечению со storage. В архивном коде per-cell AABB frustum check внутри DoClipping закомментирован — не следует описывать его как активную проверку каждой ячейки.

Parent cell не удаляется, пока нужные child cells не готовы. Это coverage handoff, предотвращающий дырки при смене детализации. Плавный переход add/remove использует dithering примерно 1.5 секунды.

### 7.3. Два разных mesh/cell cache

В active Sources/VRage.Render/Voxels/MyClipmap.Update.cs CellsCache — LRU capacity 32768 для clipmap cell state/объектов.

В MyPrecalcJobRender отдельно есть IsoMeshCache capacity 4096, но UseIsoCache по умолчанию false. Нельзя путать эти кэши.

Clipmap scheduler обновляет ближние cells чаще дальних: 1 frame вблизи/во время dithering, затем 3/25/60 frame intervals по distance buckets.

### 7.4. CPU render cell assembly

MyPrecalcJobRender выбирает bounded range с overlap. При включённом LOD morphing может построить mesh соседнего coarse LOD. Затем MyRenderCellBuilder:
- формирует render vertex attributes;
- строит morph target;
- включает текущие и morph positions в AABB;
- группирует triangles по single/multi material batches;
- deduplicates vertices в single-material batch;
- ограничивает batch до 65535 vertices и держит вспомогательный index array budget.

### 7.5. GPU upload и draw

Render thread принимает UpdateClipmapCell. MyClipmapCellProxy вызывает MyMeshes.UpdateVoxelCell. Batches объединяются, vertex streams и index stream собираются в raw data. При vertex count ≤65535 используется ushort indices, иначе uint. MoveData создаёт immutable vertex/index buffers.

MyVoxelRenderableComponent создаёт draw proxies для material parts, depth, GBuffer и Forward. Обычный scene culling и render passes рисуют треугольники.

**Фактическое поведение snapshot:** при замене содержимого render cell MyMeshes освобождает прежние GPU buffers и создаёт immutable buffers заново. Это не соответствует требованию RimClone сохранять GPU allocation для неизменившейся cell. Для RimClone нужна revision/hash проверка: unchanged mesh не загружается повторно.

### 7.6. Planet render и environment

MyRenderComponentPlanet наследует voxel clipmap для тела планеты, добавляя atmosphere, clouds и shadow helper. PlanetEnvironmentComponent / MyPlanetEnvironmentClipmapProxy / My2DClipmap обслуживают 2D hierarchical clipmap для vegetation/environment sectors. Это отдельная система, не solid terrain mesh pipeline.

## 8. Полная модель одним графом

Planet / Asteroid entity
→ Base data provider
  - Planet: sphere + six-face height cubemap + detail modulation + material/biome rules
  - Asteroid: seeded CSG filled/removed shapes + macro/detail noise + ore deposits
→ MyOctreeStorage
  - independent Content tree
  - independent Material tree
  - provider-backed leaves
  - editable 16³ micro-octree leaves
→ MyStorageBase range API + 8³ write cache
→ RangeChanged
→ separate consumers:
  - Dual Contouring → render triangles
  - LOD0 geometry cache → raycasts/intersections
  - Havok shapes → collision
  - navigation triangles → pathfinding
  - planet surface queries/environment
→ render clipmap:
  camera coverage → render-cell requests → CPU meshing → batches → render messages
  → VRage.Render11 mesh resources → GPU vertex/index buffers → depth/GBuffer/forward passes.

## 9. Правила модели, которые нужно сохранить в RimClone

1. Provider-backed base и mutable overlay должны оставаться раздельными.
2. Content и Material должны быть независимыми каналами.
3. Для каждого канала требуется своё coarse aggregation rule.
4. Локальная запись должна уточнять только затронутый путь/leaf.
5. Однородный leaf должен схлопываться обратно.
6. Storage leaf, geometry cell и render cell — разные структуры.
7. Mesh — производный кэш, а не единственная копия мира.
8. Physics/render/navigation geometry имеют разные кэши и lifecycle.
9. Dirty bounds распространяются на всех потребителей с индивидуальным halo.
10. LOD не должен удалять базовые данные или терять точность editable storage.
11. Parent render coverage сохраняется до готовности children.
12. GPU ресурсы RimClone должны обновляться по revision/hash: неизменившийся mesh не переupload'ится.
13. Любые дополнительные Flags/Ore/Biome channels должны иметь явно заданную агрегацию; их нельзя выдавать за нативный третий VRage octree.

## 10. Границы достоверности

- Внутренний native implementation VRage.Native.IsoMesher.Calculate/CalculateMaterials не раскрыт в C# source. ABI и output layout частично восстановлены по публичному SE1 forwarder, но internal surface solver/QEF и runtime поведение актуальной x64 DLL ещё не проверены.
- Часть asteroid/planet generator data загружается из definitions и noise modules; для точного повторения генерации нужно дополнительно разбирать загрузку generator definitions/assets.
- Это архивный публичный source snapshot; он не подтверждает все детали более новых закрытых сборок.

## 11. Навигация по per-file анализу

Сводная модель собрана по отдельным per-file анализам:
- [Storage и координатные файлы](space-engineers-storage-files.md)
- [Генерация, CSG, planet providers и editing](space-engineers-generation-files.md)
- [Meshing, geometry cache, physics и navigation](space-engineers-geometry-files.md)
- [Clipmap, render messages и GPU renderer](space-engineers-render-files.md)
- [Planet/environment, network, debug и legacy файлы](space-engineers-supporting-files.md)
- [Voxel HLSL materials и terrain draw shaders](space-engineers-voxel-shaders.md)
- [Native IsoMesher ABI и возможность повторного использования](space-engineers-native-iso-mesher.md)

GPU material/shader technology описана отдельно в [per-file HLSL анализе](space-engineers-voxel-shaders.md): там разобраны TriplanarSingle/Multi, texture arrays, normal-based projection weights, dithering и Depth/GBuffer/Forward shader stages.

Список имён методов находится в [функциональном индексе](space-engineers-function-map.md). Это только вспомогательный индекс, а не описание архитектуры.
