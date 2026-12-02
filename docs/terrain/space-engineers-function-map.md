# Space Engineers 1 / VRage — вспомогательный индекс классов и функций

> Это только быстрый индекс методов и API. Он НЕ является описанием технологии каждого файла и не задаёт модель всей системы. Для per-file анализа читай [цельную модель террейна](space-engineers-terrain-model.md) и пять документов с разбором исходных файлов: storage, generation/editing, geometry/physics/navigation, render/GPU и supporting/environment/legacy.


**Назначение:** карта подсистем и функций по публичному исходному коду Space Engineers 1. Документ описывает ответственность классов, входы/выходы и связи между ними. Исходный код в RimClone не копируется.

**Версия источника:** публичный репозиторий KeenSoftwareHouse/SpaceEngineers, ветка master. Репозиторий архивирован 6 января 2022 года и прямо помечен авторами как неактуальная версия игры. Поэтому ниже зафиксировано устройство именно этой открытой версии, а не утверждение о внутренностях последнего коммерческого билда.

Основные ссылки:
- [KeenSoftwareHouse/SpaceEngineers](https://github.com/KeenSoftwareHouse/SpaceEngineers)
- [Sandbox.Game — проект](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Sandbox.Game.csproj)
- [VRage.Render — проект](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/VRage.Render/VRage.Render.csproj)
- [VRage.Render11 — проект](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/VRage.Render11/VRage.Render11.csproj)

---

## 1. Краткая схема (не заменяет архитектурный разбор)

В VRage террейн — не сохранённый треугольный меш и не одна плотная 3D-матрица. Источник истины — объёмное хранилище. Из него независимо получают:

- значения Content и Material;
- выборки на нужном LOD;
- треугольную изоповерхность;
- collision shapes и raycast-ускорители;
- навигационные треугольники;
- render clipmap cells.

Упрощённая схема:

MyVoxelBase / MyPlanet
→ IMyStorage
→ MyStorageBase
→ MyOctreeStorage
→ Content tree + Material tree
→ IMyIsoMesher / MyDualContouringMesher
→ MyIsoMesh
→ MyRenderCellBuilder
→ MyClipmapCellBatch
→ MyClipmap
→ MyClipmapCellProxy / MyMeshes
→ GPU vertex/index buffers
→ voxel render passes.

У планет есть дополнительный источник базовых данных — MyPlanetStorageProvider. Он вычисляет базовую форму и материалы процедурно; октодерево хранит локальные изменения поверх provider-backed основы.

## 2. Важные реальные размеры и единицы

В открытом исходном коде указаны:

| Параметр | Значение | Код |
|---|---:|---|
| Базовый voxel pitch | 1 метр | MyVoxelConstants.VOXEL_SIZE_IN_METRES |
| Geometry cell | 8 × 8 × 8 вокселей | GEOMETRY_CELL_SIZE_IN_VOXELS_BITS = 3 |
| Physical geometry cell | 8 × 8 × 8 метров | GEOMETRY_CELL_SIZE_IN_METRES |
| Editable octree leaf | 16 × 16 × 16 вокселей | LeafLodCount = 4 |
| Render LOD count | 16 уровней | MyCellCoord.MAX_LOD_COUNT |
| Render cell at LOD 0–4 | 32 вокселя по стороне на данном LOD | RenderCellSizeInLodVoxelsShift = 5 |
| Render cell at LOD 5+ | 16 вокселей по стороне на данном LOD | shift становится 4 |

Последнее правило не означает, что ячейки резко становятся физически вдвое меньше. Каждый следующий LOD также удваивает размер вокселя. Например, LOD4: 32 × 16 м = 512 м; LOD5: 16 × 32 м = 512 м.

Это три разные сетки, которые нельзя путать:

1. **16³ storage leaf** — гранулярность редактируемого октодерева.
2. **8³ geometry cell** — мелкая сетка для треугольных пересечений и физики.
3. **Render cell** — более крупная ячейка clipmap, пересчитываемая для камеры и LOD.

Для RimClone нельзя автоматически копировать размер 1 м: он относится к открытой версии SE. Геометрический смысл подсистем переносим, физический масштаб выбирается отдельно.

## 3. Владелец террейна и публичный контракт

### 3.1 MyVoxelBase

Файл: [MyVoxelBase.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Game/MyVoxelBase.cs)

Это базовая сущность voxel-map. Она связывает storage с игровым миром: transform, координаты, bounding boxes, материал, редактирование и события изменения.

Ключевые функции:

- Init(...), InitVoxelMap(...) — подключение storage и расчёт локальных/мировых границ.
- GetObjectBuilder(...) — сохранение параметров сущности.
- GetIntersectionWithLine(...), CountPointsInside(...), IsOverlapOverThreshold(...) — геометрические запросы к voxel map.
- GetVoxelContentInBoundingBox_Fast(...), GetContainedVoxelCoords(...), GetVoxelRangeTypeInBoundingBox(...) — анализ содержимого области.
- IntersectStorage(...) — запрос пересечения области со storage.
- RequestVoxelOperationSphere/Capsule/Box/Ramp/Elipsoid(...) — создание операций изменения объёма.
- RequestVoxelCutoutSphere(...), CreateVoxelMeteorCrater(...) — специальные выемки/кратеры.
- GetFilledStorageBounds(...) — определение заполненной области.
- storage_RangeChanged(...) — реакция сущности на изменившийся диапазон хранения.

### 3.2 MyVoxelMap, MyPlanet

Файлы:
- [MyVoxelMap.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Game/Entities/MyVoxelMap.cs)
- [MyPlanet.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Game/Entities/Planet/MyPlanet.cs)

MyVoxelMap — обычный voxel-объект/астероид, который подключает storage и отслеживает его изменения.

MyPlanet — планета с процедурным provider, сферической формой, планетарными секторами, атмосферой, физикой и окружением. Планета не сводится к обычной заранее материализованной воксельной матрице.

### 3.3 IMyStorage и MyStorageBase

Файлы:
- [IMyStorage.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/Storage/IMyStorage.cs)
- [MyStorageBase.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/Storage/MyStorageBase.cs)

IMyStorage — контракт чтения/записи объёмных данных. MyStorageBase даёт общую реализацию и синхронизацию.

Основные операции MyStorageBase:

- LoadFromFile, Load — загрузка storage.
- Save, SaveCompressedData — сериализация и сжатое сохранение.
- Reset — сброс выбранных типов данных.
- ReadRange — чтение прямоугольного объёма на заданном LOD.
- WriteRange — запись диапазона и уведомление о его изменении.
- Intersect(BoundingBox), Intersect(Line) — пространственные запросы.
- Pin, Unpin, Close — время жизни и защита storage на время операций.
- ReadRangeAdviseCache — внутренний путь чтения, который может сообщить storage о выгодном кэшировании.
- RangeChanged — сигнал системам, зависящим от поверхности, физики и рендера.

Смысл API: все потребители обращаются к одной модели данных через диапазонные операции, а не читают внутренние массивы напрямую.

## 4. Главная структура хранения: MyOctreeStorage

Файл: [MyOctreeStorage.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/Storage/MyOctreeStorage.cs)

### 4.1 Два независимых октодерева

MyOctreeStorage содержит отдельные наборы:

- m_contentNodes + m_contentLeaves;
- m_materialNodes + m_materialLeaves.

Это не один узел со смешанным Content|Material. Запись плотности и покраска материала проходят по независимым структурам.

В этом классе **нет третьего равноправного дерева игровых Flags**. Occlusion присутствует как тип запрашиваемых данных, но в планетарном provider рассчитывается/возвращается через материал-провайдер; это не отдельная третья пара m_occlusionNodes/m_occlusionLeaves.

### 4.2 Размер иерархии

- Размер storage становится кубическим и округляется вверх до степени двойки по максимальной стороне.
- LeafLodCount = 4, значит нижняя leaf-область имеет сторону 16 вокселей.
- Макроуровень адресует большие области; на нижнем уровне данные передаются в IMyOctreeLeafNode.

### 4.3 Функции MyOctreeStorage

- InitTreeHeight() — определение глубины макродерева.
- ResetInternal(...) — очистка выбранных каналов; если есть provider, корневой регион становится provider-backed leaf.
- ReadRangeInternal(...) — чтение Content/Material/Occlusion с нужного LOD.
- WriteRangeInternal(...) — подготовка write context отдельно для Content и Material.
- WriteRange(...) — рекурсивный split только пересекаемых макроузлов.
- ReadFromProvider(...) — получение базовых данных для provider-backed области.
- FillOutOfBounds(...) — заполнение части запроса, выходящей за storage bounds.
- LoadInternal(...), SaveInternal(...) — восстановление и сериализация деревьев и листьев.
- Copy() — создание копии storage.
- Voxelize(...) — материализация provider-backed данных по диапазонам.
- IntersectInternalWStack(...) — обход октодерева для пересечения с линией.

### 4.4 Что происходит при первой локальной записи

Если запись попадает в provider-backed область:

1. Макроузел делится только по пути к нужному leaf.
2. Для остальных дочерних областей сохраняются provider leaves.
3. Из provider считывается прежнее содержимое редактируемого leaf, если запись не покрывает его полностью.
4. Создаётся MyMicroOctreeLeaf.
5. В него попадают изменённые данные.
6. Если leaf в итоге однороден, его можно убрать и оставить родителю одно значение.

Таким образом, изменение одного места не заставляет заранее разворачивать всю планету/мир в dense 3D array.

## 5. Нижний уровень: MyOctreeNode, MySparseOctree, листья

### 5.1 MyOctreeNode

Файл: [MyOctreeNode.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/Storage/MyOctreeNode.cs)

Один узел описывает восемь дочерних областей:

- ChildMask — 8-битная маска присутствующих дочерних узлов;
- Data[8] — байтовое значение/сводка каждой дочерней области.

Функции:

- HasChild, SetChild, ClearChildren — работа с маской;
- SetData, GetData, SetAllData — запись/чтение восьми байтов;
- AllDataSame — проверка однородности;
- ComputeFilteredValue — агрегирование восьми значений;
- ContentFilter — фильтр для плотности;
- MaterialFilter — фильтр для материала;
- IsoSurfaceFilterInternal — специальный алгоритм выбора значения вокруг изоповерхности, присутствующий в коде как отдельный фильтр.

В текущем static constructor назначены ContentFilter = SignedDistanceFilterInternal и MaterialFilter = HistogramFilterInternal.

### 5.2 MySparseOctree

Файл: [MySparseOctree.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/Storage/MySparseOctree.cs)

Это разреженное октодерево внутри отдельного канала/leaf.

Функции:

- Build(...), BuildNode(...) — построение дерева из данных; перечислитель использует Morton order.
- Build(singleValue) — инициализация всего дерева единым значением.
- GetFilteredValue() — сводное значение дерева для родителя.
- ReadRange(...) — чтение native/coarse range.
- WriteRange(...) — рекурсивная запись только затронутых областей.
- Intersect(BoundingBoxI), Intersect(Line) — проверки пересечений с деревом.
- ReplaceValues(...) — замена material IDs при изменениях таблицы материалов.
- DebugDraw(...) — визуализация структуры дерева.
- WriteTo, ReadFrom — сериализация.

Если восемь дочерних областей одинаковы и дочерний узел не имеет своих детей, дочерний узел удаляется, а его значение остаётся в родителе. Именно это схлопывание экономит память.

### 5.3 MyMicroOctreeLeaf

Файл: [MyMicroOctreeLeaf.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/Storage/MyMicroOctreeLeaf.cs)

Editable leaf 16³:

- BuildFrom(MyStorageData) — упаковать данные в sparse octree;
- BuildFrom(byte) — сделать однородный leaf;
- ReadRange, WriteRange — чтение и запись диапазона;
- TryGetUniformValue — можно ли удалить leaf и вернуть родителю одно значение;
- ReadFrom, WriteTo — сериализация;
- Intersect(...) — пересечения на уровне micro tree.

### 5.4 MyProviderLeaf

Файл: [MyProviderLeaf.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/Storage/MyProviderLeaf.cs)

Provider leaf read-only:

- ReadRange(...) перенаправляет выборку в IMyStorageDataProvider.ReadRange.
- GetFilteredValue() запрашивает у provider агрегированное значение на данном LOD.
- Intersect(...) делегирует пространственное пересечение provider.
- WriteRange(...) запрещён.

Это позволяет хранить базовую форму как функцию/компактный источник данных, а локальные правки держать в редактируемых micro leaves.

## 6. Что именно хранится: Content, Material, Occlusion

### Content

- Byte value.
- 0 соответствует пустоте, 255 — полностью заполненному вокселю.
- Частичное значение используется на границе/переходе заполненности.
- Для родительских LOD VRage не просто выбирает среднее: SignedDistanceFilterInternal переводит значения в нормализованную signed-distance величину, агрегирует и масштабирует оценку по уровню.

Важно: базовый Content — это не float SDF без потерь. Это байтовая заполненность, из которой дерево строит coarse summary.

### Material

- Byte material index.
- NULL_MATERIAL — отсутствие материала.
- HistogramFilterInternal выбирает самый частый ненулевой материал в восьми детях.
- Material definitions хранят физические/визуальные свойства отдельно от voxels.

### Occlusion

- Может запрашиваться как MyStorageDataTypeEnum.Occlusion.
- Для планеты его рассчитывает MyPlanetMaterialProvider.ReadOcclusion.
- Не следует путать с отдельным третьим sparse-octree деревом Content/Material: в рассмотренном MyOctreeStorage такого дерева нет.

## 7. Базовая генерация планеты

Файлы:
- [MyPlanetStorageProvider.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/Planet/MyPlanetStorageProvider.cs)
- [MyPlanetShapeProvider.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/Planet/MyPlanetShapeProvider.cs)
- [MyPlanetMaterialProvider.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/Planet/MyPlanetMaterialProvider.cs)
- [MyHeightCubemap.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/Planet/MyHeightCubemap.cs)

### 7.1 MyPlanetStorageProvider

Функции:

- Init(seed, generator, radius) — инициализация планеты по seed и generator definition.
- ReadRange(...) — общий вход чтения Content/Material/Occlusion.
- GetDistanceToPoint(...) — расстояние до базовой формы.
- GetMaterialAtPosition(...) — материал в точке.
- Intersect(BoundingBoxI), Intersect(Line) — быстрые пространственные запросы.
- SupportedFlags() — поддерживаемые флаги чтения.

Чтение Content делегируется Shape provider. Если регион пустой, Material/Occlusion можно заполнить сразу константами. Иначе выполняется чтение материала/occlusion.

### 7.2 MyPlanetShapeProvider

Базовая форма планеты:

- ReadContentRange(...) — выдаёт Content для запрошенного диапазона/LOD.
- SignedDistanceLocalCacheless(...), SignedDistanceLocal(...) — вычисление положения относительно поверхности.
- GetValueForPositionWithCache/Cacheless(...) — получение высоты на cubemap face.
- SampleHeightBicubic, SampleHeightBilinear — выборки высотной карты.
- ProjectToSurface(...) — проекция точки на поверхность.
- GetDistanceToSurfaceWithCache/Cacheless(...) — высота/расстояние до поверхности.
- IntersectBoundingBox(...), IntersectLine(...) — быстрые запросы границ и луча.
- GetBounds(...) — границы участка.

Планета в этой реализации начинается как сферическая форма плюс cubemap height data и detail modulation. Это не то же самое, что произвольный полный 3D field с пещерами во всём теле планеты.

### 7.3 MyPlanetMaterialProvider

- ReadMaterialRange(...) — выдача материалов по запросу storage.
- ReadOcclusion(...) — данные окклюзии.
- PrepareRulesForBox(...) — подготовка материал-правил для области.
- GetMaterialForPosition(...), GetPositionParams(...) — материал/параметры поверхности в точке.
- GetLayeredMaterialForPosition(...) — выбор слоёв материала и связанных значений (например, biome/spawn/occlusion данных).

## 8. Создание и редактирование террейна

Файлы:
- [MyVoxelGenerator.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/MyVoxelGenerator.cs)
- [MyCsgShapeBase.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/Storage/MyCsgShapeBase.cs)
- [MyCsgShapeSphere.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/Storage/MyCsgShapeSphere.cs)
- [MyCsgShapeCapsule.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/Storage/MyCsgShapeCapsule.cs)
- [MyCsgShapeTorus.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/Storage/MyCsgShapeTorus.cs)
- [MyCsgBox.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/Storage/MyCsgBox.cs)
- [MySessionComponentVoxelHand.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Game/SessionComponents/MySessionComponentVoxelHand.cs)

### 8.1 MyVoxelBase — команды редактирования

RequestVoxelOperationSphere, RequestVoxelOperationCapsule, RequestVoxelOperationBox, RequestVoxelOperationRamp, RequestVoxelOperationElipsoid принимают параметры формы, материал и тип операции. Сначала переводят/синхронизируют операцию, затем меняют локальный storage.

Операция завершается записью затронутого диапазона, после чего OnVoxelChanged сообщает о новом диапазоне.

### 8.2 MyVoxelGenerator — собственно изменение данных

- RequestPaintInShape, RequestFillInShape, RequestCutOutShape — публичные маршруты команд.
- FillInShape(...) — увеличить Content внутри объёма формы и назначить материал.
- PaintInShape(...) — изменить Material, не меняя Content.
- CutOutShape(...) — уменьшить Content по объёму формы.
- CutOutShapeWithProperties(...) — выемка с подсчётом извлечённого материала/объёма и optional damage material.
- MakeCrater(...) — специализированная операция кратера.
- ComputeShapeBounds, GetVoxelShapeDimensions, GetCellCorners — ограничение операций реальной областью формы и обработка её диапазонов.
- OnVoxelChanged(...) — распространение события изменения.

Операции обрабатывают диапазоны небольшими порциями, читают нужные каналы, меняют только их и записывают обратно. Paint не обязан переписывать Content; Cut может не читать Material, когда он не нужен.

### 8.3 CSG-формы

MyCsgShapeBase задаёт общий контракт:

- Contains(...) — классификация области;
- SignedDistance(...) — значение формы с macro/detail modulation;
- SignedDistanceUnchecked(...) — путь без части проверок;
- DeepCopy, ShrinkTo, Center, ReleaseMaps.

Реализации в этой версии: sphere, capsule, torus, box и simple sphere. На уровне игрового Voxel Hand дополнительно есть Box, Capsule, Ramp, Sphere, Ellipsoid и AutoLevel.

### 8.4 MySessionComponentVoxelHand

Отвечает за инструмент редактирования игрока:

- выбор кисти и материала;
- изменение масштаба/радиуса и положения;
- снаппинг и проекция к voxel surface;
- Fill, Paint, CutOut;
- построение preview/gizmos и GUI параметров.

### 8.5 MyVoxelOperationsSessionComponent

Сессия batch-операций:
- Add(...) — зарегистрировать storage;
- WritePending(...) — применить pending writes;
- FlushCaches(...) — сбросить кэши после операций;
- Remove(...) — снять storage с обслуживания.

## 9. Изоповерхность и треугольный меш

Файлы:
- [IMyIsoMesher.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/IMyIsoMesher.cs)
- [MyDualContouringMesher.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/MyDualContouringMesher.cs)
- [MyVoxelVertex.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/MyVoxelVertex.cs)
- [MyVoxelTriangle.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/MyVoxelTriangle.cs)

### MyDualContouringMesher

- Precalc(MyIsoMesherArgs) — сформировать mesh для geometry cell.
- Precalc(storage, lod, voxelStart, voxelEnd, ...) — сформировать mesh для конкретного диапазона.
- FixCacheMaterial(...) — заменить material ID, выходящие за допустимую таблицу.
- ComputeAndAssignOcclusion() — объявлен в C# wrapper, но тело в этой версии пустое.

Порядок в Precalc:

1. Расширить диапазон на один sample со всех сторон, чтобы вычислить нормали на краях.
2. Прочитать Content на запрошенном LOD.
3. Если storage сообщает EmptyContent/FullContent либо выборка не содержит изоповерхности — вернуть null, не создавая mesh.
4. Передать byte content/material buffers в VRage.Native.IsoMesher.Calculate.
5. Отдельным запросом прочитать Material и, при необходимости, Occlusion.
6. Передать материалы через IsoMesher.CalculateMaterials.
7. Завершить mesh через IsoMesher.Finish.
8. Записать PositionOffset/PositionScale/CellStart/CellEnd, абсолютные vertex-cell координаты и вернуть MyIsoMesh.

### Важное ограничение исходников

VRage.Native.IsoMesher вызывается из C#, но внутренний алгоритм находится в native-компоненте. В открытом C# wrapper видны входы/выходы и последовательность вызовов, но не весь внутренний код построения QEF/вершин Dual Contouring. Поэтому точные детали native-решателя нельзя утверждать только по этому C# файлу.

### MyIsoMesh

Данные результата:
- Positions;
- Normals;
- Materials;
- Cells — привязка вершины к voxel cell;
- Ambient;
- Triangles.

Это уже треугольная поверхность. В рендер не отправляется один куб на каждый занятый воксель.

## 10. Геометрия для физики и raycast — отдельный путь

Файл: [MyVoxelGeometry.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/MyVoxelGeometry.cs)

MyVoxelGeometry — не render clipmap. Это CPU-кэш треугольной геометрии для пересечений:

- GetCell(...) — получить геометрию 8³ geometry cell или построить её через IsoMesher.
- TryGetCell(...), TryGetMesh(...) — поиск в кэше.
- SetMesh(...) — сохранить mesh; код прямо ограничивает этот кэш наиболее подробным LOD0.
- Intersect(Line) — пройти потенциально пересекаемые geometry cells и проверить треугольники.
- Intersects(Sphere) — проверить треугольники в пересекаемых ячейках.
- storage_RangeChanged(...) — удалить затронутые geometry-cell данные и empty flags.

m_isEmptyCache сжимает состояние пустых ячеек в 64-битные блоки по 4×4×4 cells.

Нужное следствие: в VRage есть отдельная высокоточная геометрия для запросов физики и отдельные render cells, которые подбирает clipmap. Нельзя считать, что один и тот же mesh cache обслуживает все задачи.

## 11. Физика и навигация как потребители storage

### Физика

Файл: [MyVoxelPhysicsBody.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/MyVoxelPhysicsBody.cs)

Ключевые функции:
- CreateRigidBodies, UpdateRigidBodyShape;
- RequestShapeBlocking, RequestShapeBlockingLod1;
- CreateMesh(storage, cell);
- CreateShape(mesh, simple);
- InvalidateRange(...);
- GenerateAllShapes, PrefetchShapeOnRay;
- OnBatchTaskComplete(...).

Для коллизий используются физические shapes (Havok), создаваемые из локальных треугольных mesh cells. Есть отдельные уровни/режимы collision geometry и batch updates. Это не GPU mesh.

### Навигация

Файл: [MyVoxelNavigationMesh.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Game/AI/Pathfinding/MyVoxelNavigationMesh.cs)

Ключевые функции:
- InvalidateRange(...) — отметить изменённую область.
- RefreshOneChangedCell, AddOneMarkedCell — обновлять navmesh порциями.
- AddCell(...) — получить треугольную геометрию и построить nav triangles.
- RemoveCell(...), RemoveTerrainTriangle(...) — удалить устаревшие навигационные элементы.
- FindPath, FindPathGlobal — поиск маршрута.
- RemoveFarHighLevelGroups(...), MarkCellsOnPaths() — управление иерархией/navmesh.

Таким образом, Storage — источник данных; render mesh, collision mesh и navigation mesh — независимые производные структуры.

## 12. Основные выводы для RimClone

1. Копировать нужно не «меш планеты», а архитектурное разделение storage/provider/mesher/clipmap.
2. Content и Material должны быть самостоятельными каналами с разными правилами агрегации.
3. Provider-backed base + локальные editable leaves позволяют не материализовать весь мир.
4. Размер 16³ относится к editable leaf, 8³ — к collision/raycast geometry cell; render cells имеют другой размер.
5. Треугольники — derived output. Источник истины остаётся объёмным storage.
6. LOD принадлежит системе представления/clipmap, а не должен разрушать базовые данные.
7. Открытый wrapper MyDualContouringMesher зависит от native IsoMesher; точную реализацию native алгоритма из одного C# wrapper восстановить нельзя.
8. Встроенный формат материалов SE — byte IDs. Для RimClone с более чем 255 материалами потребуется собственный mapping/encoding, а не слепое копирование этого ограничения.
9. Игровые флаги не следует выдавать за штатный третий octree channel SE: сначала надо определить их семантику и правило агрегации.

---

## 13. Индекс исходных файлов

| Подсистема | Основные файлы |
|---|---|
| Storage API | Storage/IMyStorage.cs, Storage/MyStorageBase.cs |
| Macro octree | Storage/MyOctreeStorage.cs, Storage/MyOctreeStorage.Serialization.cs |
| Octree primitives | Storage/MyOctreeNode.cs, Storage/MySparseOctree.cs |
| Leaves | Storage/MyMicroOctreeLeaf.cs, Storage/MyProviderLeaf.cs, Storage/IMyOctreeLeafNode.cs |
| Data provider | Storage/IMyStorageDataProvider.cs |
| Planet | Planet/MyPlanetStorageProvider.cs, Planet/MyPlanetShapeProvider.cs, Planet/MyPlanetMaterialProvider.cs, Planet/MyHeightCubemap.cs |
| Editing | MyVoxelBase.cs, MyVoxelGenerator.cs, Storage/MyCsgShape*.cs, MySessionComponentVoxelHand.cs |
| Meshing | IMyIsoMesher.cs, MyDualContouringMesher.cs, MyVoxelVertex.cs, MyVoxelTriangle.cs |
| Query mesh | MyVoxelGeometry.cs, MyVoxelGeometry.CellData.cs |
| Render jobs | MyPrecalcComponent.cs, MyPrecalcJob.cs, MyPrecalcJobRender.cs, MyRenderCellBuilder.cs |
| Clipmap | VRage.Render/Voxels/MyClipmap*.cs |
| GPU cells | VRage.Render11/GeometryStage/MyClipmapHandler.cs, MyClipmapCellProxy.cs, Geometry/MyMeshes.cs, Actor/Components/MyVoxelRenderableComponent.cs |
| Collision | MyVoxelPhysicsBody.cs, Game/Entities/MyVoxelPhysics.cs |
| Navigation | Game/AI/Pathfinding/MyVoxelNavigationMesh.cs, MyVoxelPathfinding.cs |
