# Per-file разбор: генерация мира, CSG, planet providers и редактирование

Этот документ разбирает файлы, которые создают базовую форму террейна, вычисляют материалы и изменяют storage. Астероидная CSG-модель и планетарная cubemap-модель рассмотрены отдельно: это разные технологии.

## A. Asteroid procedural generation

### 1. Sources/Sandbox.Game/Game/World/Generator/MyCompositeShapes.cs

Набор генераторов геометрических описаний астероида. Он не создаёт triangle mesh и не разворачивает полную voxel matrix. По seed, размеру и generator entry собирает MyCompositeShapeGeneratedData: macro/detail noise modules, массивы filled/removed CSG shapes, default material и ore deposits.

Внутри используются случайные положения, размеры и повороты фигур. Поэтому сложный силуэт можно описать малым набором форм, а не массивом заранее сохранённых треугольников. Реальные samples вычисляются позднее provider при bounded query.

### 2. Sources/Sandbox.Game/Game/World/Generator/MyCompositeShapeProvider.cs

Runtime provider астероидного объёма и один из самых важных файлов VRage.

Постоянное состояние provider компактно: generator index, seed, size и version. При создании/загрузке он повторно создаёт MyCompositeShapeGeneratedData. В памяти находятся описания фигур и noise modules, а не полный плотный массив.

Content algorithm:
1. Преобразовать requested LOD range в query AABB и bounding sphere.
2. Для removed shapes вызвать Contains; если весь запрос вырезан, заполнить его EMPTY.
3. Для filled shapes проверить пересечение; если ни одна форма не задевает запрос, заполнить EMPTY.
4. Если запрос целиком внутри filled shape и не задет removed shape, заполнить FULL.
5. Для смешанной области оценивать signed distance в samples: union заполненных shapes = минимум их расстояний; union удалений = минимум расстояний вырезов; итог = max(distFill, -distRemoved).
6. Применить macro/detail modulation.
7. Нормализовать поле относительно LOD voxel size и перевести в byte Content.

Material вычисляется отдельно: сначала ищутся deposits, пересекающие область. Если deposits отсутствуют — область заполняется DefaultMaterial. Иначе material выбирается для samples, попавших внутрь deposit shapes.

Provider также сериализует compact generator state и восстанавливает генератор по seed, поддерживает distance/material point queries и AABB/line intersection.

Архитектурная роль: астероид — компактная параметрическая модель CSG, а не сохранённый список surface triangles.

### 3. Sources/Sandbox.Game/Game/World/Generator/MyCompositeShapeOreDeposit.cs

Обёртка над рудным deposit: хранит геометрию области и правило получения material definition для точки. Связывает spatial shape с материалом, не смешивая его с Content field.

### 4. Sources/Sandbox.Game/Engine/Voxels/Storage/MyCsgShapeBase.cs

Базовый контракт процедурной CSG-фигуры: Contains для broad-phase bounds, SignedDistance/SignedDistanceUnchecked, macro/detail noise modules, clone/shrink/center и release ресурсов. В комментариях задан signed-distance convention: знак показывает внутри/снаружи, а величина нормализуется размером sample текущего LOD.

Это описание математической формы, а не массив её поверхности. Provider сначала отсеивает целые области, затем вычисляет точные samples только там, где форма пересекает запрос.

### 5. Sources/Sandbox.Game/Engine/Voxels/Storage/MyCsgBox.cs

Осевая коробка. SDF использует расстояние до box boundary; Contains расширяет/сужает box с учётом LOD для быстрого отсечения. Это базовый CSG primitive без noise deformation.

### 6. Sources/Sandbox.Game/Engine/Voxels/Storage/MyCsgShapeSphere.cs

Сферический primitive: расстояние до центра минус радиус. Параметры задают амплитуду/частоту macro deviation и detail frequency. Noise влияет в основном на область возле поверхности, а не на весь окружающий объём.

### 7. Sources/Sandbox.Game/Engine/Voxels/Storage/MyCsgShapeCapsule.cs

Капсула между двумя точками. Для sample вычисляется ближайшая точка на ограниченном отрезке, затем радиус вычитается из расстояния. После этого применяется macro/detail modulation. Подходит для вытянутых тел и соединений.

### 8. Sources/Sandbox.Game/Engine/Voxels/Storage/MyCsgShapeTorus.cs

Тор. Положение переводится в локальную систему через inverse rotation; SDF рассчитывается как расстояние до центрального кольца с малым радиусом трубки. Это пример формы с отверстием/кольцевой топологией.

### 9. Sources/Sandbox.Game/Engine/Voxels/Storage/MyCsgSimpleSphere.cs

Облегчённая сферическая форма без полного набора деформаций. Используется там, где нужна дешёвая sphere distance функция.

## B. Planet procedural generation

### 10. Sources/Sandbox.Game/Engine/Voxels/Planet/MyPlanetStorageProvider.cs

Верхний provider планеты. Соединяет seed/radius/generator definition с двумя подсистемами:
- MyPlanetShapeProvider выдаёт Content и высотную форму;
- MyPlanetMaterialProvider выдаёт Material и Occlusion.

При инициализации определяет cubic storage extent по радиусу и максимальной высоте, затем создаёт shape и material providers.

ReadRange распределяет запрос: Content идёт в Shape; если Content полностью пустой, Material получает NULL_MATERIAL и Occlusion — нули; иначе Material/Occlusion читаются через MaterialProvider. Provider также сериализуется, поддерживает distance/material point queries и spatial intersection.

Это фасад между MyOctreeStorage и планетарными алгоритмами, а не сам heightmap и не mesher.

### 11. Sources/Sandbox.Game/Engine/Voxels/Planet/MyPlanetShapeProvider.cs

Геометрический provider планетарной поверхности. Базовая модель — сфера плюс elevation из six-face height cubemap и detail modulation.

Для точки:
1. определяется радиальное расстояние от центра;
2. рассчитываются cube face и UV;
3. высота выбирается из face;
4. поверхность интерполируется bicubic или bilinear;
5. высота добавляется к радиусу;
6. радиальное расстояние сравнивается с фактическим surface radius, формируя signed-distance-like значение.

Класс содержит cache coefficient cells, bounds для быстрого отсечения, coarse bilinear path, detailed bicubic path, ProjectToSurface, DistanceToSurface, AABB/line intersections и ReadContentRange.

Это не полный 3D CSG generator для всего тела планеты. Он задаёт сферическую оболочку и её рельеф; пещеры/тоннели хранятся как edits в MyOctreeStorage.

### 12. Sources/Sandbox.Game/Engine/Voxels/Planet/MyHeightCubemap.cs

Данные высоты одной из шести граней:
- ushort height values;
- padded border samples (resolution + 2);
- copy ranges между face buffers;
- FinishFace для стыков/углов;
- height/gradient helpers;
- bounds, height and line queries.

Главная технология — pruning tree min/max height. Если запрос выше максимума или ниже минимума участка, его можно отсеять на грубом уровне, не перебирая все пиксели.

### 13. Sources/Sandbox.Game/Engine/Voxels/Planet/MyCubemapHelpers.cs

Переводит направление в 3D в cube face + UV и обратно. Содержит ориентации граней, sample coordinate projection, выбор ближайшей грани и helpers для соседних переходов. Это обеспечивает согласованную адресацию на шести гранях и предотвращает разрывы на их рёбрах.

### 14. Sources/Sandbox.Game/Engine/Voxels/Planet/MyPlanetCubemaps.cs

Общий контейнер wrapped cubemap и 2D данные каждой из шести граней.

MyWrappedCubemap хранит шесть одинаковых face objects, синхронизирует edge/corner borders, копирует стороны соседних граней и вызывает FinishFace. MyCubemapData<T> — generic face buffer для Material/Ore/Biome/Occlusion maps. Дополнительные структуры хранят height detail textures и tile/pattern textures.

Это не 3D voxel storage. Это двумерные карты поверхности, которые planet providers используют при расчёте Content/Material.

### 15. Sources/Sandbox.Game/Engine/Voxels/Planet/MyPlanetMaterialProvider.cs

Материальный генератор поверхности планеты. По высоте, широте/долготе, slope и LOD выбирает:
- material layer;
- biome rule;
- ore mapping;
- blending maps;
- occlusion.

ReadMaterialRange обслуживает bounded ranges, PrepareRulesForBox выбирает правила, которые могут влиять на область, GetLayeredMaterialForPosition собирает слои материала, ReadOcclusion выдаёт occlusion samples.

В отличие от asteroid provider, где материал связан с CSG ore deposit shapes, planetary material в основном определяется правилами поверхности/биомами и maps.

### 16. Sources/Sandbox.Game/Engine/Voxels/Planet/MyPlanetMaterialProvider.Tree.cs

Структурные типы VoxelMaterial, PlanetMaterial, PlanetMaterialRule и PlanetBiome. Rule умеет проверять высоту, latitude/longitude и slope. Этот partial file задаёт модель правил; их применение находится в основном MyPlanetMaterialProvider.cs.

### 17. Sources/Sandbox.Game/Engine/Voxels/Planet/MyPlanetMaterialProvider.Debug.cs

Debug view вычисленного материала/поверхностных параметров. Помогает понять, какое правило и слой выбраны в конкретной точке; не участвует в обычной генерации surface geometry.

## C. Definitions и игровые параметры генерации

### 18. Sources/Sandbox.Game/Definitions/MyPlanetGeneratorDefinition.cs

Runtime data-driven config планеты: параметры генератора, surface details, материалы, surface rules, биомы, руды, атмосфера и распределение environment objects. Алгоритмы остаются в provider, а definitions дают исходные данные и правила.

### 19. Sources/VRage.Game/ObjectBuilders/Definitions/MyObjectBuilder_PlanetGeneratorDefinition.cs

Сериализуемый object-builder для generator definition: material layers, biome/surface rules, ore mappings, planet maps, atmosphere и environment definitions. Это persisted/config representation, не сам runtime generator.

### 20. Sources/Sandbox.Game/Definitions/MyVoxelMaterialDefinition.cs

Игровое описание voxel material: ID/index, визуальные и физические свойства, используемые поверхностью, физикой, бурением и повреждениями. Storage хранит компактный byte ID; definition раскрывает его семантику.

### 21. Sources/Sandbox.Game/Definitions/MyVoxelModifierDefinition.cs

Definition-level модификаторы voxel material/terrain. Это конфигурация модификаторов, а не отдельная spatial data structure.

### 22. Sources/Sandbox.Game/Definitions/MyDx11VoxelMaterialDefinition.cs

Renderer-facing описание voxel material для DX11 pipeline: визуальные ресурсы/параметры, которые использует voxel material system. Отделяет игровой material definition от GPU представления.

### 23. Sources/VRage.Game/ObjectBuilders/Definitions/MyObjectBuilder_VoxelMaterialDefinition.cs

Сериализуемое представление игровых voxel material definitions.

### 24. Sources/VRage.Game/ObjectBuilders/Definitions/MyObjectBuilder_Dx11VoxelMaterialDefinition.cs

ObjectBuilder renderer-facing voxel material settings.

### 25. Sources/VRage.Game/ObjectBuilders/Definitions/MyObjectBuilder_VoxelMaterialModifierDefinition.cs

ObjectBuilder material modifier definitions.

## D. Создание игрового объекта и редактирование overlay

### 26. Sources/Sandbox.Game/Game/World/MyWorldGenerator.Planet.cs

Создаёт planet entity из prefab/generator definition, seed, радиуса и позиции. Связывает world-generation config с MyPlanet и его storage provider. Сам GPU triangles не генерирует.

### 27. Sources/Sandbox.Game/Game/Entities/Planet/MyPlanet.cs

Игровая сущность планеты поверх MyVoxelBase. Владеет provider reference, atmosphere, planet physics sectors, spawn/surface queries, сохранением и жизненным циклом. Создаёт MyVoxelPhysics для локальных физических регионов. Storage generation и GPU meshing остаются в других подсистемах.

### 28. Sources/Sandbox.Game/Game/Entities/MyVoxelMap.cs

Игровая сущность обычной voxel map/asteroid. Подключает IMyStorage, transform и render component, слушает Storage.RangeChanged и распространяет изменения. В отличие от MyPlanet не имеет планетарных атмосферных/секторных подсистем.

### 29. Sources/Sandbox.Game/Game/MyVoxelBase.cs

Общий владелец voxel entity. Переводит world brush transforms в storage-local coordinates, вычисляет operation bounds, отправляет синхронизированные команды и вызывает MyVoxelGenerator. Связывает gameplay tools со storage.

### 30. Sources/Sandbox.Game/Engine/Voxels/MyVoxelGenerator.cs

Применяет Fill, Paint, Cut и рассчитывает объём brush shape в voxel coordinates. Содержит game brush shapes Box, Sphere, Ellipsoid, Ramp и Capsule.

Это не procedural CSG:
- CSG shape описывает базовый procedural world;
- game brush shape задаёт отдельную операцию редактирования;
- MyVoxelGenerator применяет эту операцию к существующему IMyStorage.

Fill меняет Content и Material; Paint меняет только Material; Cut уменьшает Content. Bounds операций вычисляются заранее и диапазоны обрабатываются частями.

### 31. Sources/Sandbox.Game/Game/SessionComponents/MySessionComponentVoxelHand.cs

Gameplay voxel brush tool: выбор формы и материала, масштаб/радиус, transform, snap/project-to-surface, preview/gizmos, GUI controls и вызов Fill/Paint/CutOut. Это input/UI layer, не storage и не mesher.

### 32. Sources/Sandbox.Game/Game/Screens/Helpers/MyToolbarItemVoxelHand.cs

Toolbar integration для Voxel Hand: активация, деактивация и жизненный цикл игрового инструмента.

### 33. Sources/Sandbox.Game/Game/Screens/Helpers/MyGuiControlVoxelHandSettings.cs

GUI параметры brush shape/material/scale. UI wrapper над состоянием Voxel Hand.

### 34. Sources/Sandbox.Game/Game/Screens/MyGuiScreenVoxelHandSetting.cs

Экран настроек Voxel Hand. Пользовательский слой инструмента редактирования.

### 35. Sources/Sandbox.Game/Definitions/VoxelHand/MyVoxelHandDefinition.cs

Definition brush presets и конфигурации кистей.

### 36. Sources/VRage.Game/ObjectBuilders/Definitions/MyObjectBuilder_VoxelHandDefinition.cs

Сериализуемая форма voxel-hand definitions.

### 37. Sources/Sandbox.Game/Game/Entities/MyVoxelClipboard.cs

Copy/cut/paste voxel map. Управляет clipboard entity/storage, preview transform, placement tests, physics visibility и вставкой нового voxel object. Это перенос целого storage объекта, не локальная CSG операция.

### 38. Sources/Sandbox.Game/Game/Entities/MyVoxelMapExtensions.cs

Утилиты и extension-level glue для MyVoxelMap/storage операций.

### 39. Sources/Sandbox.Game/ModAPI/MyVoxelMap_ModAPI.cs

Публичный ModAPI wrapper для отдельной voxel map сущности.

### 40. Sources/Sandbox.Game/ModAPI/MyVoxelMaps_ModAPI.cs

Публичный ModAPI wrapper коллекции voxel maps.

### 41. Sources/Sandbox.Game/ModAPI/MyVoxelShapes_ModAPI.cs

ModAPI адаптеры форм кисти к внутренним game-side MyShape types.

### 42. Sources/VRage.Game/ModAPI/IMyVoxelBase.cs

Публичный контракт voxel base для модов/игровых интеграций.

### 43. Sources/VRage.Game/ModAPI/IMyVoxelMap.cs

Публичный контракт обычной voxel map.

### 44. Sources/VRage.Game/ModAPI/IMyVoxelMaps.cs

Публичный контракт коллекции voxel maps.

### 45. Sources/VRage.Game/ModAPI/IMyVoxelShape.cs

Общий публичный контракт редактирующей формы.

### 46. Sources/VRage.Game/ModAPI/IMyVoxelShapeBox.cs

Публичный тип Box brush.

### 47. Sources/VRage.Game/ModAPI/IMyVoxelShapeCapsule.cs

Публичный тип Capsule brush.

### 48. Sources/VRage.Game/ModAPI/IMyVoxelShapeRamp.cs

Публичный тип Ramp brush.

### 49. Sources/VRage.Game/ModAPI/IMyVoxelShapeSphere.cs

Публичный тип Sphere brush.

### 50. Sources/VRage.Game/ObjectBuilders/Voxels/MyObjectBuilder_Planet.cs

Save representation planet entity: generator/storage identity, transform, atmosphere и planet state. Сама octree payload сериализуется storage format отдельно.

### 51. Sources/VRage.Game/ObjectBuilders/Voxels/MyObjectBuilder_VoxelMap.cs

Save representation обычной voxel map entity и её storage reference/transform.

### 52. Sources/VRage.Game/ObjectBuilders/Definitions/MyObjectBuilder_PlanetPrefabDefinition.cs

Сериализуемый конфигурационный объект planet prefab.

### 53. Sources/VRage.Game/ObjectBuilders/Definitions/MyObjectBuilder_VoxelMapStorageDefinition.cs

Сериализуемое описание voxel map storage content.

## E. Поддерживающие файлы создания мира

### 54. Sources/Sandbox.Game/Definitions/MyPlanetPrefabDefinition.cs

Runtime definition planet prefab, связывающая prefab identity с generator и настройками создания планеты.

### 55. Sources/Sandbox.Game/Definitions/MyVoxelMapStorageDefinition.cs

Runtime definition для voxel-map storage content.

### 56. Sources/Sandbox.Game/Game/World/Generator/MyProceduralPlanetCellGenerator.cs

Генерирует planet environment cells: деревья, растения, объекты поверхности. Это не solid terrain content generator.

### 57. Sources/Sandbox.Game/Game/Entities/MyPlanetDetailModulator.cs

Planet detail modulation helper, связывает surface details планет с мелкомасштабной вариацией. Не является storage или renderer.

## F. Границы этого слоя

- Эти файлы описывают генерацию/редактирование данных, но не GPU rendering; он разобран в space-engineers-render-files.md.
- Полная реализация noise modules и native IsoMesher требует отдельного анализа.
- Planet heightfield и asteroid arbitrary CSG — разные исходные модели. Их объединяет Storage API, но не формула генерации.


## G. Планетарные ore deposits

### 58. Sources/Sandbox.Game/Game/World/Generator/MyCompositeOrePlanetDeposit.cs

Специализированная генерация рудных тел внутри планетарного слоя. Класс наследует MyCompositeShapeOreDeposit, получает base shape, seed, допустимый диапазон глубин и cumulative ore probabilities.

Технология:
- оценивает shell volume между minDepth/maxDepth;
- из оценки выбирает число deposit volumes;
- deterministic seed выбирает направление и глубину каждого deposit;
- deposits адресуются в пространстве крупными 1000m sectors, чтобы быстро находить потенциальную рудную область по cell key;
- внутри выбранной области создаётся CSG simple sphere случайного размера;
- ore probability mapping выбирает тип руды, после чего подбирается конкретный material definition для этого ore type;
- GetMaterialForPosition обращается только к cell, соответствующей координате точки, и возвращает материал, если точка внутри deposit shape.

Это отдельный алгоритм распределения рудных тел. Он не заменяет MyPlanetMaterialProvider surface layer rules и не является material octree.
