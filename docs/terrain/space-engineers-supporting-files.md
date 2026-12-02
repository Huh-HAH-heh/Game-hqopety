# Per-file разбор: planet environment, игровые владельцы, network, debug и legacy

Этот документ закрывает вспомогательные файлы из source tree, которые не являются главным octree/mesher/render path, но связывают террейн с остальной игрой. Здесь также перечислены старые/неактивные файлы, чтобы их случайно не принять за production subsystem.

## A. World entity registry и planet spatial hierarchy

### 1. Sources/Sandbox.Game/Game/Entities/MyVoxelMaps.cs

Менеджер всех voxel map entities. Добавляет/удаляет MyVoxelBase, выполняет AABB/sphere overlap queries, ищет voxel map под именем и связывает render clipmap ID с game render component. Это registry игровых объектов, не storage кэш.

### 2. Sources/Sandbox.Game/Game/Entities/Planet/MyPlanets.cs

Session-level registry объектов MyPlanet. Предоставляет регистрацию/удаление и список planet entities. Это простой owner/manager, а не planetary generator.

### 3. Sources/Sandbox.Game/Game/Entities/Planet/MyPlanet.Sectors.cs

Partial class MyPlanet для дочерней entity hierarchy. Подготавливает spatial hierarchy планеты и выполняет AABB/sphere/line queries по дочерним объектам. Эта структура используется для планетарных environment sectors и объектов, а не для октодерева Content.

### 4. Sources/Sandbox.Game/Game/Entities/Planet/MyPlanetSectorId.cs

Компактный ID environment sector: кодирует X/Y sector coordinates, cube face, LOD и parent identity/entity ID. Позволяет адресовать sectors across six cubemap faces и иерархические уровни.

### 5. Sources/Sandbox.Game/Game/Entities/Planet/MyPlanetCubemapHelper.cs

Game-entity-side геометрия planet cubemap: проецирует local position на cube face и UV, переводит координаты между гранями и задаёт forward/up basis. Используется environment/surface sector code. Не путать с Engine/Voxels/MyCubemapHelpers.cs, которая участвует в volume/height provider sampling.

### 6. Sources/Sandbox.Game/Game/Entities/Planet/MyGravityProviderComponent.cs

Абстрактный контракт gravity provider: world gravity, range test, multiplier и working state. Это отдельная физическая система, которая использует планету как gravitational source, но не участвует в terrain mesh generation.

### 7. Sources/Sandbox.Game/Game/Entities/Planet/MySphericalNaturalGravityComponent.cs

Реализация сферического gravity field планеты. Рассчитывает направление к planetary center, гравитационную величину и зону действия. Геометрия поверхности для неё нужна через planet transform/radius, но она не читает triangle mesh.

### 8. Sources/Sandbox.Game/Game/SessionComponents/MyPlanetTrackComponent.cs

Сессионный manager для tracking planet entities и связанных tracking state. Не изменяет storage и не строит геометрию.

### 9. Sources/Sandbox.Game/Game/SessionComponents/MySessionComponentPlanetAmbientSounds.cs

Выбирает ближайшую планету и по height/latitude/sun angle выбирает environmental sound rules. Это потребитель planet surface parameters, а не часть terrain renderer.

## B. Вторая система clipmap — environment, не solid terrain

### 10. Sources/Sandbox.Game/Game/WorldEnvironment/My2DClipmap.cs

Общая 2D quadtree clipmap для планетарных environment sectors. У каждого внутреннего узла четыре child nodes; leaf и internal nodes имеют handler objects. При изменении camera position/LOD дерево делит (Split) или объединяет (Join) четыре сектора, освобождая и переиспользуя handler nodes через allocator/free list.

Это самостоятельная 2D иерархия на поверхности cube face. Она не хранит Content/Material byte samples и не выдаёт solid triangle mesh.

### 11. Sources/Sandbox.Game/Game/Entities/Planet/MyPlanetEnvironmentClipmapProxy.cs

Реализация IMy2DClipmapNodeHandler для одного environment sector node. Связывает clipmap node с MyEnvironmentSector, управляет Split/Join, закрытием, LOD commit и dependency tracking между outgoing/incoming sector proxies. Смысл зависимостей — старый сектор не уничтожается раньше, чем новый LOD/children готовы и приняли его работу.

### 12. Sources/Sandbox.Game/Game/Entities/Planet/MyPlanetEnvironmentComponent.cs

Основной owner planetary environment. Инициализирует шесть 2D clipmaps (по одной на cube face), создает procedural environment providers и поддерживает sectors:
- camera distance/height выбирает нужные LOD ranges;
- клипмапы запрашивают сектора;
- сектора генерируют environment instances;
- lazy/parallel work распределяет создание объектов;
- отдельно поддерживается physics/collision для environment objects;
- clear areas и collision rasterization отключают элементы, пересекающиеся с базами/постройками.

Это не часть объёмного octree или 3D surface meshing. Это второй, отдельный terrain-adjacent renderer/streamer: он размещает vegetation, rocks, trees и другие объекты на поверхности.

### 13. Sources/Sandbox.Game/Game/Entities/Planet/MyPlanetEnvironmentSessionComponent.cs

Session-level scheduler всех MyPlanetEnvironmentComponent. Обновляет planet environments периодически, запускает lazy updates и занимается отключением environment items, перекрывающихся с grid blocks. Подписывается на entity/grid events и регистрирует providers для debug.

### 14. Sources/Sandbox.Game/Game/WorldEnvironment/Modules/MyVoxelMapEnvironmentProxy.cs

Environment module proxy, который превращает environment items определённого типа в реальные voxel map entities (например, камни/детальные voxel formations). По sector data выбирает definition/storage prefab, задаёт transform и deterministic ID, загружает storage и создаёт MyVoxelMap. Управляет регистрацией, reference counting, LOD/physics commit и удалением map objects, когда сектор уходит.

Это мост между 2D environment sectors и отдельными 3D voxel map objects. Он может создавать дополнительный voxel terrain entity, но не расширяет основной planet storage.

### 15. Sources/Sandbox.Game/Game/WorldEnvironment/Definitions/MyVoxelMapCollectionDefinition.cs

Definition коллекции voxel map prefabs для environment. Определяет, какие storage files, modifiers и варианты могут быть выбраны для конкретного environment item.

### 16. Sources/Sandbox.Game/Game/WorldEnvironment/ObjectBuilders/MyObjectBuilder_PlanetEnvironmentComponent.cs

Сериализуемое состояние planet environment component/provider data. Сохраняет состояние, необходимое для восстановления секторов/провайдеров окружения, отдельно от planet volume storage.

### 17. Sources/Sandbox.Game/Game/WorldEnvironment/ObjectBuilders/MyObjectBuilder_VoxelMapCollectionDefinition.cs

ObjectBuilder для voxel-map collection definitions: serialized content/config, из которой runtime создаёт MyVoxelMapCollectionDefinition.

## C. Дополнительные spatial acceleration и segmentation

### 18. Sources/Sandbox.Game/Engine/Models/MyModelOctree.cs

Треугольный spatial index для обычных моделей. Реализует IMyTrianglePruningStructure и выполняет line/sphere/AABB intersection против model triangles. Это не voxel data octree и не terrain storage; он ускоряет hit tests у традиционных mesh models.

### 19. Sources/Sandbox.Game/Engine/Models/MyModelOctreeNode.cs

Узел model triangle octree. Хранит/разделяет triangle indices по spatial bounds, оптимизирует children и recursively выполняет line/sphere tests. Не путать с MyOctreeNode, который хранит byte summaries volume channels.

### 20. Sources/Sandbox.Game/Engine/Utils/MyVoxelSegmentation.cs

Утилита конвертации набора filled voxel coordinates в крупные axis-aligned Segment boxes. Есть несколько компромиссов алгоритма:
- ExtraSimple быстро наращивает длинные X/Y/Z сегменты, но создаёт больше boxes;
- Fast/Simple/Optimized меняют баланс времени и числа сегментов;
- post-process удаляет вложенные segments, обрезает и объединяет соседние прямоугольные области.

Это не постоянная модель terrain и не mesher. Это способ сгруппировать уже выбранные занятые samples/voxels в удобные объёмные сегменты для downstream задач.

### 21. Sources/Sandbox.Game/Game/Entities/Debris/MyDebrisVoxel.cs

Voxel debris entity and physics. Использует material/density/scale для построения debris physics shape и поведения обломка. Это runtime fragment/physics consumer после разрушения, а не источник исходного terrain.

### 22. Sources/Sandbox.Game/Game/Entities/MyVoxelMapExtensions.cs

Extension GetPositionOnVoxel: находит geometry cell около точки, строит вертикальную линию через её центр и спрашивает MyVoxelGeometry triangle intersection, чтобы вернуть позицию на поверхности. Показывает, что gameplay queries обращаются к CPU geometry cache, а не к render mesh.

### 23. Sources/Sandbox.Game/Game/Extensions/VoxelBaseExtensions.cs

Extension methods для voxel base queries, например получение material по world position через storage. Удобный glue layer для systems, которым не нужно знать внутренний provider/octree.

## D. Network replication и persistence вокруг entities

### 24. Sources/Sandbox.Game/Game/Replication/MyVoxelReplicable.cs

Network streaming/replication wrapper для MyVoxelBase. Передаёт voxel entity и её storage clients, определяет network priority, save/load serialization, streaming state, cancellation и bounds. Это транспорт entity/storage данных по multiplayer, не surface mesh streaming.

### 25. Sources/SpaceEngineers.Game/Entities/MyPlanetSectorReplicable.cs

Отдельная replicable для planet environment sectors. Передаёт environment sector entity/physics readiness и зависит от planet entity. Это не 3D surface clipmap cell replication.

### 26. Sources/VRage.Game/ObjectBuilders/Components/MyObjectBuilder_SpacePlanetTrackComponent.cs

Сериализуемое состояние planet tracking component.

### 27. Sources/VRage.Game/ObjectBuilders/MyObjectBuilder_ToolbarItemVoxelHand.cs

Serialized toolbar item, который позволяет сохранить выбор/наличие Voxel Hand tool.

## E. Debug visualization и diagnostics

### 28. Sources/Sandbox.Game/Game/EntityComponents/DebugRenders/MyDebugRenderComponentPlanet.cs

Debug drawing planet state: отображение planet bounds, surface/physics/environment helper overlays и related debug data. Это диагностический визуализатор, не runtime terrain renderer.

### 29. Sources/Sandbox.Game/Game/EntityComponents/DebugRenders/MyDebugRenderComponentVoxelMap.cs

Debug visualization voxel map: storage bounds, cell/geometry diagnostics, intersections и spatial state. Не участвует в normal rendering.

### 30. Sources/Sandbox.Game/Game/GUI/DebugInputComponents/PlanetsDebugInputComponent/MyPlanetsDebugInputComponent.cs

Основной debug input controller планет: выбирает planet target и маршрутизирует команды в partial files Info/Misc/Shape/Sectors/SectorTree.

### 31. Sources/Sandbox.Game/Game/GUI/DebugInputComponents/PlanetsDebugInputComponent/MyPlanetsDebugInputComponent.Info.cs

Диагностические данные планеты: размеры, generator/provider parameters и runtime information.

### 32. Sources/Sandbox.Game/Game/GUI/DebugInputComponents/PlanetsDebugInputComponent/MyPlanetsDebugInputComponent.Misc.cs

Разрозненные debug commands и вспомогательные planetary toggles.

### 33. Sources/Sandbox.Game/Game/GUI/DebugInputComponents/PlanetsDebugInputComponent/MyPlanetsDebugInputComponent.Shape.cs

Debug operations над planetary shape/provider, визуализация параметров поверхности и изменение/проверка shape settings.

### 34. Sources/Sandbox.Game/Game/GUI/DebugInputComponents/PlanetsDebugInputComponent/MyPlanetsDebugInputComponent.Sectors.cs

Debug view/update planetary environment and physics sectors.

### 35. Sources/Sandbox.Game/Game/GUI/DebugInputComponents/PlanetsDebugInputComponent/MyPlanetsDebugInputComponent.SectorTree.cs

Диагностика planet environment sector hierarchy/2D clipmap tree.

### 36. Sources/Sandbox.Game/Game/GUI/DebugInputComponents/VoxelsDebugInputComponent/MyVoxelDebugInputComponent.cs

Основной debug input controller voxel maps: регистрирует tools и разделяет diagnostics на partial files.

### 37. Sources/Sandbox.Game/Game/GUI/DebugInputComponents/VoxelsDebugInputComponent/MyVoxelDebugInputComponent.IntersectBB.cs

Инструменты для AABB-vs-storage/geometry intersection tests.

### 38. Sources/Sandbox.Game/Game/GUI/DebugInputComponents/VoxelsDebugInputComponent/MyVoxelDebugInputComponent.IntersectRay.cs

Инструменты для line/ray intersection и проверки triangle hit data.

### 39. Sources/Sandbox.Game/Game/GUI/DebugInputComponents/VoxelsDebugInputComponent/MyVoxelDebugInputComponent.Physics.cs

Debug commands, проверки и визуализация voxel collision shapes, uniform grid и physics invalidation.

### 40. Sources/Sandbox.Game/Game/GUI/DebugInputComponents/VoxelsDebugInputComponent/MyVoxelDebugInputComponent.StorageWriteCache.cs

Диагностика StorageBase write cache: dirty/cached chunks, queued writes и cache content. Полезен для наблюдения за отдельной write-cache технологией из MyStorageBase.Cache.cs.

### 41. Sources/Sandbox.Game/Game/GUI/DebugInputComponents/VoxelsDebugInputComponent/MyVoxelDebugInputComponent.Tools.cs

Debug utilities для voxel storage, включая операции проверки/уменьшения storage и инструменты диагностики.

### 42. Sources/Sandbox.Game/Game/Screens/DebugScreens/Game/MyGuiScreenDebugPlanets.cs

GUI debug screen для планетарных generator/provider/LOD/sector параметров.

### 43. Sources/Sandbox.Game/Game/Screens/DebugScreens/Game/MyGuiScreenDebugVoxels.cs

GUI debug screen для voxel maps и storage/geometry/physics diagnostics.

### 44. Sources/Sandbox.Game/Game/Screens/DebugScreens/Game/MyGuiScreenDebugVoxelsMaterials.cs

GUI для voxel material definitions and material rendering diagnostics.

### 45. Sources/Sandbox.Game/Game/AI/Pathfinding/MyVoxelPathfindingLog.cs

Diagnostics/recording для изменений voxel navmesh: логирует cell additions/removals и storage writes, воспроизводит операции и рисует debug state. Не является runtime pathfinding algorithm.

## F. Render-side supporting files, не разобранные в основном render документе

### 46. Sources/VRage.Render/Messages/MyRenderMessageCreateRenderVoxelDebris.cs

Game-to-render message для создания render object voxel debris. Это визуальный обломок, не terrain clipmap cell.

### 47. Sources/VRage.Render/Messages/MyRenderMessageCreateRenderVoxelMaterials.cs

Передаёт полный набор voxel material definitions/resources render side.

### 48. Sources/VRage.Render/Messages/MyRenderMessageUpdateRenderVoxelMaterials.cs

Передаёт изменение render-side material table/resources после первоначальной регистрации.

### 49. Sources/VRage/MyRenderVoxelMaterialData.cs

Общий render-facing data structure для voxel material. Содержит информацию, нужную render pipeline, но не является storage material channel.

## G. Legacy или смежные файлы, которые нельзя принять за active 3D terrain path

### 50. Sources/VRage/Voxels/MyClipmap.cs

Старый вариант clipmap manager под namespace VRage.Voxels. В compile list Sources/VRage/VRage.csproj он отсутствует. Active implementation находится в Sources/VRage.Render/Voxels/MyClipmap.cs.

### 51. Sources/VRage/Voxels/MyClipmap.LodLevel.cs

Legacy LodLevel counterpart. Не входит в VRage project compile list; active version — Sources/VRage.Render/Voxels/MyClipmap.LodLevel.cs.

### 52. Sources/VRage/Voxels/MyClipmap.RequestCollector.cs

Legacy request queue. Не активная реализация; текущая находится в VRage.Render/Voxels.

### 53. Sources/VRage/Voxels/MyClipmap.Update.cs

Legacy update scheduler, не включённый в VRage.csproj. Не смешивать его с active scheduler в VRage.Render.

### 54. Sources/VRage/Voxels/IMyClipmapCell.cs

Legacy cell interface. Отличается от render-side interface и не является действующим handler contract Render11.

### 55. Sources/VRage/Voxels/IMyClipmapCellHandler.cs

Legacy handler interface с дополнительными merge hooks. Active Render11 implementation использует VRage.Render.Voxels.IMyClipmapCellHandler.

### 56. Sources/VRage.Render11/GeometryStage/VoxelStreaming.cs

Файл содержит в основном закомментированный прототип voxel cell streamer с occlusion query stages и TODO по взаимодействию с game thread. Не считать действующей streaming системой.

## H. Дополнительные сущности и данные, не являющиеся solid terrain

- MyVoxelMapEnvironmentProxy создаёт дополнительные voxel map entities как planet environment items; это отдельные объекты поверхности, а не изменение базового planet storage.
- MyPlanetEnvironmentComponent управляет vegetation/environment sectors через 2D clipmap; она не заменяет 3D MyClipmap surface renderer.
- MyModelOctree/MyModelOctreeNode ускоряют пересечения обычных model triangles; они не являются MyOctreeStorage.
- MyVoxelSegmentation собирает уже существующий набор заполненных voxel positions в box segments; она не задаёт основную persistent terrain data structure.
- MyGravityProviderComponent/MySphericalNaturalGravityComponent используют planet position/radius для гравитации, но не читают GPU mesh.
- MySessionComponentPlanetAmbientSounds использует planet height/latitude/sun angle для звукового правила, не меняя terrain.
- MyVoxelReplicable и MyPlanetSectorReplicable отвечают за multiplayer streaming/replication entities/sectors, а не за triangle mesh construction.

## I. Итог классификации

Из 174 файлов, найденных по связанным с voxel/planet/clipmap именам в source tree:
- прямое хранилище и координатная модель — отдельный storage документ;
- генерация и редактирование — generation документ;
- surface/physics/navigation — geometry документ;
- active clipmap и GPU path — render документ;
- оставшиеся entity/environment/debug/network/legacy файлы — этот документ.

Файлы с похожими названиями не обязательно относятся к одной системе. В частности, model triangle octree, volume sparse octree, geometry triangle octree, 2D planet environment clipmap и 3D terrain clipmap — пять различных технологий.


## J. Дополнительные direct-source файлы, пропущенные в первом разборе

### 57. Sources/Sandbox.Game/Engine/Voxels/IMyVoxelDrawable.cs

Game/render bridge contract. Описывает минимальные свойства сущности, которые нужны terrain renderer: IMyStorage, size, world/local origin, orientation, storage min, render component и clipmap scale group. MyRenderComponentVoxelMap работает с этим контрактом, чтобы не зависеть от конкретного типа entity MyVoxelMap или MyPlanet.

### 58. Sources/Sandbox.Game/Engine/Voxels/MyCubemapHelpers.cs

Основной engine-side cubemap coordinate mapping для planet volume provider. По 3D local position определяет face, строит UV/sample coordinates, переводит координаты на заданную face, вычисляет forward/up и пересечения face borders. Этот файл используется геометрическими planet provider calculations. Он отдельный от Game/Entities/Planet/MyPlanetCubemapHelper.cs, который обслуживает game/sector/environment coordinate operations.

### 59. Sources/Sandbox.Game/Engine/Voxels/Storage/MyCsgSimpleSphere.cs

Упрощённый CSG sphere primitive. Вычисляет distance от центра минус radius и содержит облегчённую bounds classification. Не является основным complex sphere provider; это лёгкий вариант фигуры для случаев без полного macro/detail modulation.

### 60. Sources/Sandbox.Game/Game/EntityComponents/Renders/MyRenderComponentDebrisVoxel.cs

Render component отдельного voxel debris object. Передаёт debris material index и texture coordinate scale/offset в render object. Это visual representation обломка, не clipmap terrain renderer.

### 61. Sources/Sandbox.Game/Game/WorldEnvironment/Definitions/MyVoxelMapCollectionDefinition.cs

Runtime definition набора voxel-map environment prefabs. Хранит выбор storage files и material modifiers, из которых MyVoxelMapEnvironmentProxy создаёт отдельные мелкие voxel entities на planet surface.

### 62. Sources/Sandbox.Game/Game/WorldEnvironment/ObjectBuilders/MyObjectBuilder_VoxelMapCollectionDefinition.cs

Сериализуемый data format этой коллекции environment voxel map definitions. Это content configuration, а не storage payload.

