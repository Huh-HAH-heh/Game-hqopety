# Per-file разбор: Storage, octree и координатная модель VRage

Этот документ описывает каждый файл ядра хранения, а не перечень его методов. Для каждого файла указано: какие данные/структуры он вводит, какую технологию реализует, на кого опирается и что передаёт дальше.

## A. Контракт хранилища

### 1. Sources/Sandbox.Game/Engine/Voxels/Storage/IMyStorage.cs

Это игровой storage-контракт поверх более общего VRage IMyStorage. Он задаёт единую точку доступа к миру для рендера, физики, навигации и инструментов редактирования.

Технология файла:
- range API: чтение Content/Material на запрошенном LOD и запись только LOD0;
- RangeChanged event с min/max и маской изменённых каналов;
- spatial query: AABB intersection и line intersection;
- DataProvider reference, StoragePin, Shared/Closed state и Copy;
- extensions для clamp координаты, чтения материала в точке и debug bounds.

Существенная архитектурная деталь: consumer запрашивает диапазон через интерфейс, а не знает, хранится ли данные в octree, генерируются процедурно или лежат в кэше. Более высокие LOD доступны для чтения, но изменения выполняются на native LOD0.

### 2. Sources/Sandbox.Game/Engine/Voxels/Storage/IMyStorageDataProvider.cs

Контракт процедурного источника. Он описывает не storage целиком, а генератор данных, который можно подключить к storage как read-only основу.

Файл вводит:
- атрибут регистрации ProviderTypeId;
- MyVoxelDataRequest: LOD, min/max, offset, requested channels, optimization flags и target buffer;
- IMyStorageDataProvider: сериализация собственного компактного состояния, range reads, supported flags, debug draw, reindex material, material/distance queries и spatial intersections.

Технология — «описание генератора + bounded sampling». Provider не обязан заранее создавать полную 3D матрицу. Он генерирует только тот прямоугольный участок и LOD, которые запросил storage. Два конкретных provider — MyPlanetStorageProvider и MyCompositeShapeProvider — используют один и тот же контракт, хотя генерируют форму совершенно разными алгоритмами.

### 3. Sources/Sandbox.Game/Engine/Voxels/Storage/IMyOctreeLeafNode.cs

Абстракция листа macro octree. Она позволяет одному macro storage tree содержать разные типы листьев без знания их внутренней реализации.

Интерфейс требует:
- типа и размера сериализуемого chunk;
- минимальных voxel coordinates и признака ReadOnly;
- GetFilteredValue для summary в родительском узле;
- ReadRange и WriteRange;
- реакции на замену provider и reindex материалов;
- AABB/line intersection.

Именно здесь разрезается зависимость macro tree от физической реализации листа. MyProviderLeaf и MyMicroOctreeLeaf реализуют общий контракт, но первый вычисляет данные через provider, а второй хранит editable octree.

## B. Основной storage и кэши

### 4. Sources/Sandbox.Game/Engine/Voxels/Storage/MyStorageBase.cs

Базовый класс жизненного цикла, сериализации и диапазонного доступа. Он не является самим octree: конкретную структуру реализует MyOctreeStorage.

Технология файла:
- общая загрузка и сохранение storage формата;
- GZip compressed save и LRU cache загруженных storage;
- FastResourceLock для операций над основной структурой;
- Pin/Unpin/Close для безопасного времени жизни;
- общий ReadRange/WriteRange вход;
- RangeChanged событие;
- связь со встроенным MyVoxelGeometry cache;
- compatibility dispatch между старым Cell форматом и текущим Octree форматом.

При записи класс инвалидирует сохранённый compressed snapshot. При чтении он учитывает кэш отложенных изменений. Важная роль MyStorageBase — гарантировать, что любой consumer видит один согласованный storage API, независимо от конкретного backend.

### 5. Sources/Sandbox.Game/Engine/Voxels/Storage/MyStorageBase.Cache.cs

Отдельная write-cache подсистема. Её VoxelChunk имеет размер 8³ и содержит плотные Content/Material byte arrays, Dirty/Cached flags, MaxLod и HitCount.

Это не primary storage tree и не render cell. Смысл кэша — собирать небольшие операции редактирования, не переписывая macro tree после каждого кистевого sample.

Технология:
- concurrent dictionary чанков;
- очередь dirty chunks для последующей записи;
- age queue для очистки редко используемых чистых chunks;
- dynamic AABB tree, чтобы быстро находить кэшированные области, пересекающие запрос;
- coarse data levels, которые вычисляются фильтрами Content/Material;
- ReadRange накладывает dirty cache на базовое хранилище;
- WritePending ограничивает объём flush work за один проход; в этом source snapshot MaxWriteJobWorkMillis = 6 ms;
- после WriteCacheCap новых pending entries операции могут перейти на write-through.

Этот файл объясняет, почему в VRage есть ещё 8³ структура помимо 16³ micro leaf и 8³ geometry cell. Это временный write path, а не формат постоянного хранения.

### 6. Sources/Sandbox.Game/Engine/Voxels/Storage/MyStorageBase.Compatibility.cs

Миграционный адаптер старого storage формата Cell в новый MyOctreeStorage.

Старый формат хранил данные по data cells с маркером EMPTY/FULL/MIXED. Для MIXED читались отдельные Content bytes. Материалы могли сериализоваться как таблица индексов или старые имена; Compatibility_LoadCellVoxelMaterial восстанавливает актуальный definition mapping.

Технология файла — backward compatibility import: старый формат разворачивается во временный MyStorageData и записывается диапазонами в новое octree storage. Это не активный алгоритм runtime-регионов, а механизм загрузки старых миров.

### 7. Sources/Sandbox.Game/Engine/Voxels/Storage/MyVoxelOperationsSessionComponent.cs

Сессионный координатор отложенных voxel writes. Он регистрирует storages, вызывает WritePending и сбрасывает/очищает кэши в рамках update lifecycle.

Технология: storage-level batching и централизованный flush, чтобы множество локальных кистевых операций можно было применить контролируемыми порциями. Этот класс координирует кэш MyStorageBase, но не содержит саму octree-геометрию.

## C. Основное разреженное дерево

### 8. Sources/Sandbox.Game/Engine/Voxels/Storage/MyOctreeStorage.cs

Главный persistent volumetric storage backend.

Он хранит:
- кубический power-of-two logical extent;
- отдельные Content macro nodes и leaves;
- отдельные Material macro nodes и leaves;
- подключённый IMyStorageDataProvider;
- 16³ leaf granularity.

Технология:
- macro sparse octree по 8 дочерним областям;
- provider-backed leaves для неизменённой основы;
- editable micro-octree leaves для изменённых участков;
- рекурсивный bounded range read/write;
- преобразование read-only provider leaf в editable micro leaf при первой локальной записи;
- coarse reads по node summaries;
- схлопывание однородного leaf/subtree;
- intersection с AABB и line;
- debug visualization и Voxelize materialization operation.

Ключевой алгоритм первой записи: дерево делит только путь к области записи; sibling-области остаются provider-backed. Если затронут только фрагмент leaf, старые данные этого leaf читаются в temporary buffer; затем создаётся writable MyMicroOctreeLeaf и накладывается изменение. Если результат становится полностью равномерным, лист можно убрать и оставить compact parent summary.

### 9. Sources/Sandbox.Game/Engine/Voxels/Storage/MyOctreeStorage.Serialization.cs

Формат постоянного сохранения octree storage.

Файл реализует chunked serialization:
- storage metadata;
- material index/name table;
- macro Content nodes;
- macro Material nodes;
- Content/Material Provider leaves;
- Content/Material editable octree leaves;
- provider descriptor и payload.

Каждая часть имеет ChunkType, Version и Size. Leaf entries сериализуют packed cell key. Editable leaf дополнительно сериализует octree payload; provider leaf обычно сохраняет только ключ области, поскольку сами данные будут восстановлены процедурным provider из компактного состояния seed/definition/radius и т.п.

Файл также читает старые 32-bit cell keys и конвертирует их в текущий 64-bit идентификатор. Поэтому persistence сохраняет не giant dense world array, а компактную структуру изменений и данные о том, как восстановить основу.

### 10. Sources/Sandbox.Game/Engine/Voxels/Storage/MySparseOctree.cs

Внутреннее разреженное дерево, которое используется внутри editable micro leaf и в других локальных данных.

Технология:
- построение из Morton-order enumerator;
- node dictionary, а не полный массив всех узлов;
- recursive BuildNode;
- child node пропускается, если все восемь дочерних значений одинаковы;
- ReadRange traverses only intersecting branches;
- WriteRange expands only touched branches;
- после записи равномерный subtree удаляется;
- aggregation delegate приходит снаружи, поэтому одно дерево можно параметризовать правилом Content или Material;
- дополнительно есть range/line intersection, replace values и stream serialization.

Это реализация локального sparse compression mechanism. MyOctreeStorage является большим macro orchestration layer; MySparseOctree — компактным локальным деревом.

### 11. Sources/Sandbox.Game/Engine/Voxels/Storage/MyOctreeNode.cs

Физическое представление одного 8-way дерева-узла.

Технология:
- один byte ChildMask;
- fixed byte Data[8];
- bitmask вместо восьми отдельных ссылок;
- child summary в каждом byte slot;
- ContentFilter и MaterialFilter;
- signed-distance-aware reduction для Content;
- histogram reduction для Material;
- uniformity tests, необходимые для collapse.

Важно: IsoSurfaceFilterInternal определён, но static constructor назначает ContentFilter = SignedDistanceFilterInternal и MaterialFilter = HistogramFilterInternal. Нельзя считать, что весь storage использует один усредняющий фильтр.

### 12. Sources/Sandbox.Game/Engine/Voxels/Storage/MyMicroOctreeLeaf.cs

Writable 16³ leaf. Он не хранит полный 16³ массив как основной persistent format, а строит внутри MySparseOctree соответствующего height.

Технология:
- BuildFrom(MyStorageData) через MortonEnumerator;
- BuildFrom(single byte) для uniform region;
- ReadRange/WriteRange через локальное octree;
- TryGetUniformValue для возврата области к compact parent representation;
- собственная serialization;
- range/line intersection.

Это granular edit unit. Он ограничивает стоимость локального редактирования и позволяет не разворачивать весь macro region.

### 13. Sources/Sandbox.Game/Engine/Voxels/Storage/MyProviderLeaf.cs

Read-only leaf, который хранит не массив данных, а связь с provider и пространственный адрес leaf.

Технология:
- перевод локальных координат leaf в provider LOD coordinates;
- делегирование ReadRange;
- GetFilteredValue через coarse provider request;
- AABB/line intersection передаются provider;
- WriteRange запрещён;
- serialized payload минимален: региональный key, не сгенерированные samples.

Это механизм lazy materialization: пока область не редактируется, её значения остаются процедурными.

## D. Процедурные CSG primitive types

### 14. Sources/Sandbox.Game/Engine/Voxels/Storage/MyCsgShapeBase.cs

Базовый контракт процедурной CSG-фигуры. В комментариях явно задан signed distance convention: знак показывает, внутри или снаружи точки относительно поверхности; результат нормализуется по lodVoxelSize.

Shape обязана поддерживать:
- Contains(AABB, sphere, LOD) — дешёвое пространственное отсечение запроса;
- SignedDistance и SignedDistanceUnchecked;
- macro/detail noise modules;
- debug draw, clone, shrink, center и release maps.

Это описание формы, а не массив её поверхности. Provider может математически проверить, пересекает ли форма requested volume, а затем вычислять точные samples только около поверхности.

### 15. Sources/Sandbox.Game/Engine/Voxels/Storage/MyCsgBox.cs

Простая осевая box SDF без шума. Файл показывает чистую формулу signed distance до box и bounded containment check. В коде прямо отмечено, что края будут особенно резкими, когда коробка совмещена с sampling raster.

### 16. Sources/Sandbox.Game/Engine/Voxels/Storage/MyCsgShapeSphere.cs

Сферический CSG primitive. Базовая дистанция — длина от центра минус радиус. Дополнительные параметры задают амплитуду и частоту macro deviation, а также detail frequency. Noise воздействует на поверхность только вблизи неё, а не по всей области бесконечно.

### 17. Sources/Sandbox.Game/Engine/Voxels/Storage/MyCsgShapeCapsule.cs

Капсула между двумя точками. Для каждой выборки вычисляется ближайшая точка на ограниченном отрезке, после чего расстояние уменьшается на радиус. Затем применяется macro/detail modulation. Используется для продолговатых CSG объёмов.

### 18. Sources/Sandbox.Game/Engine/Voxels/Storage/MyCsgShapeTorus.cs

Тор с translation и inverse rotation. Вычисляет расстояние до кольцевой формы в её локальной системе координат, затем применяет деформации. Это пример того, что shape provider способен генерировать полые/кольцевые топологии, а не только выпуклые холмы.

## E. Прочие файлы storage, напрямую участвующие в модели

### 19. Sources/VRage/Voxels/Enums.cs

Определяет Content/Material/Occlusion channels, flags, операции Cut/Fill/Paint и классификацию voxel range EMPTY/FULL/MIXED. Это общий словарь между storage, provider, editor, physics и renderer.

### 20. Sources/VRage/Voxels/MyStorageData.cs

Временный bounded query buffer. Хранит byte arrays по каналам, использует X-fastest linear addressing с заранее вычисленными шагами, поддерживает block fill, проверку iso surface и MortonEnumerator. Это staging data, не постоянная структура мира.

### 21. Sources/VRage/Voxels/MyVoxelConstants.cs

Источник глобальных значений: base sample pitch, empty/full/iso values, geometry cell size, размеры и лимиты voxel grid. Это контракт единиц измерения между storage, mesher, physics и render.

### 22. Sources/VRage/Voxels/MyCellCoord.cs

Упаковывает LOD и XYZ в 32/64-bit cell keys; поддерживает pack/unpack, сравнение и clipmap-cell hashing. Это общий компактный идентификатор для sparse nodes, work trackers, geometry cells и render cells.

### 23. Sources/VRage/Voxels/MyVoxelCoordSystems.cs

Центральная система координатных преобразований. Переводит world/local positions в voxel coordinates и отдельно в geometry/render cell coordinates. Также вычисляет AABB/position cells, физический размер render cell на данном LOD и octree-compatible storage size. Наличие отдельной конверсии для каждой сетки — архитектурная гарантия, что storage leaf нельзя случайно принять за render cell.

## F. Что это означает для RimClone

Нужно воспроизвести не имя MyOctreeStorage, а связку:
1. provider-backed compact base;
2. editable overlay с локальной материализацией;
3. independent Content/Material channels;
4. channel-specific summaries;
5. bounded read API с LOD;
6. local edit path и subtree collapse;
7. отдельные derived caches для render, collision и navigation.

RimClone может добавить дополнительные игровые spatial channels, но каждому потребуется формальная семантика редукции. Flags OR, biome majority, ore dominant material или temperature range — это разные правила, и ни одно нельзя оставлять неявным.


## G. Дополнительный CSG primitive

### 24. Sources/Sandbox.Game/Engine/Voxels/Storage/MyCsgSimpleSphere.cs

Упрощённая sphere SDF: distance = distance from center − radius, нормализованный по LOD voxel size. Реализация содержит лёгкую containment classification и используется как простой CSG shape без полного набора macro/detail параметров обычного MyCsgSphere. Это всё равно математическая форма, а не сохранённая сетка треугольников.

