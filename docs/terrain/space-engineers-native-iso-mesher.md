# VRage.Native.IsoMesher — исследование API и возможность повторного использования

> Цель: выяснить, можно ли использовать оригинальный нативный генератор поверхности Space Engineers в RimClone, не перенося весь VRage renderer. Разделяет факты из официального SE1 source snapshot, публичного C++ ABI-forwarder и более позднего decompiled API. Эти поколения нельзя считать бинарно совместимыми без проверки DLL.

## 1. Вывод на текущем этапе

**Повторное использование выглядит технически реалистичным. Старую DLL из публичного исходного архива использовать нельзя, но актуальная x64 DLL существует в установленной версии SE1.**

Важная находка: VRage.Native.dll не является неразделимой частью игрового renderer. Есть публичные примеры вызова отдельных функций native DLL из внешнего 64-bit процесса. В публичном SE1 C++ forwarder перечислены экспорты для создания mesh handle, запуска IsoMesher и копирования результата наружу.

Предпочтительный следующий путь — проверить прямой P/Invoke к **локальным файлам установленной x64 версии игры**, не копируя DLL в репозиторий и не включая её в сборку RimClone.

Статус пока **ABI reconstructed, runtime not yet proven for IsoMesher**: интерфейс достаточно хорошо виден, но реальный IsoMesher_Calculate ещё не был запущен в отдельном probe с оригинальной x64 DLL.

## 2. Какие версии источников мы сравниваем

### 2.1. Официальный открытый snapshot SE1 (исторический)

Репозиторий [KeenSoftwareHouse/SpaceEngineers](https://github.com/KeenSoftwareHouse/SpaceEngineers) архивирован, последний push был в январе 2022 года. В нём находятся:

- Sources/Sandbox.Game/Engine/Voxels/MyDualContouringMesher.cs;
- Sources/Sandbox.Game/Engine/Voxels/IMyIsoMesher.cs;
- Sources/Sandbox.Game/Game/MyPerGameSettings.cs;
- старые бинарники 3rd/VRage.Native/debug/x86/VRage.Native.dll и 3rd/VRage.Native/release/x86/VRage.Native.dll.

Последние два файла — **x86**. Они полезны для проверки исторического поведения и дизассемблирования, но не могут быть загружены в x64-процесс RimClone. В этом snapshot нет соответствующего x64 бинарника.

Исходная C#-обвязка создаёт IsoMesher, закрепляет массивы Content/Material через fixed, вызывает Calculate, затем отдельно CalculateMaterials и Finish. C# управляет подготовкой объёма и материализацией результата. Сам solver находится в нативной DLL.

Ссылки:
- [MyDualContouringMesher.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/MyDualContouringMesher.cs)
- [IMyIsoMesher.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Engine/Voxels/IMyIsoMesher.cs)
- [MyPerGameSettings.cs](https://github.com/KeenSoftwareHouse/SpaceEngineers/blob/master/Sources/Sandbox.Game/Game/MyPerGameSettings.cs)
- [Каталог старых x86 DLL](https://github.com/KeenSoftwareHouse/SpaceEngineers/tree/master/3rd/VRage.Native)

### 2.2. Актуальный SE1 Bin64

В актуальном игровом дистрибутиве имеются отдельные файлы:

- Bin64/VRage.Native.dll — native PE DLL;
- Bin64/VRage.NativeWrapper.dll — managed wrapper assembly.

SteamDB показывает изменения обеих DLL в SE1 Hotfix 1.211.019 от **26 ноября 2026 года**. Значит, текущая игра поставляет x64 вариант, хотя архив исходного кода Keen содержит только старую x86 DLL.

Ссылки:
- [Hotfix 1.211.019 — 26 Nov 2026](https://steamdb.info/patchnotes/26490156/)
- [SE1 native wrapper bridge](https://github.com/CometWorks/linux-native-wrappers)

Это также означает, что нельзя копировать старый x86 бинарник в RimClone и считать задачу решённой. Нужна пара DLL из одной актуальной установки.

## 3. Публично восстановленный native ABI SE1

В [CometWorks/linux-native-wrappers/src/VRageNative.cpp](https://github.com/CometWorks/linux-native-wrappers/blob/main/src/VRageNative.cpp) приведена независимая community-реконструкция функций, которые forwarder динамически разрешает в оригинальной VRage.Native.dll. Это не официальный ABI contract Keen и не доказательство, что каждая сигнатура совпадает со всеми версиями игры. Используем её как сильную карту для проверки через GetProcAddress и runtime probe.

Ключевые сигнатуры:

~~~cpp
// Основной проход построения поверхности
void IsoMesher_Calculate(
    void* mesh,
    int numSamples,
    uint8_t* content,
    uint8_t* material
);

// Назначение материалов уже построенным вершинам
void IsoMesher_CalculateMaterials(
    void* mesh,
    int numSamples,
    uint8_t* content,
    uint8_t* material,
    int materialOverride
);

// Создание native mesh-контейнера
void* VrVoxelMesh_Create(
    Vector3I* start,
    Vector3I* end,
    int lod
);

// Извлечение всего результата
void VrVoxelMesh_GetMeshData(
    void* instance,
    Vector3* positions,
    Vector3* normals,
    uint8_t* materials,
    Vector3I* cells,
    Byte4* color,
    VrVoxelTriangle* triangles
);
~~~

Также перечислены функции:
- VrVoxelMesh_GetVertexCount / VrVoxelMesh_GetTriangleCount;
- VrVoxelMesh_GetVertices / VrVoxelMesh_GetTriangles;
- VrVoxelMesh_GetStart / VrVoxelMesh_GetEnd;
- VrVoxelMesh_GetLod / VrVoxelMesh_GetScale;
- VrVoxelMesh_Clear / VrVoxelMesh_Release;
- VrVoxelMesh_Recycle;
- VrVoxelMesh_GetInMemorySize.

Это существенно: API содержит и генератор, и native-owned контейнер результата, и bulk-copy путь для выгрузки готовой геометрии. Для своего рендерера не требуется использовать внутренние GPU buffers Space Engineers.

### 3.1. Формат результата

Публичный forwarder фиксирует layout:

| Тип | Layout |
|---|---:|
| Vector3 | 3 × float = 12 bytes |
| Vector3I | 3 × int32 = 12 bytes |
| Byte4 | 4 bytes |
| VrVoxelTriangle | 3 × ushort, Pack=2 = 6 bytes |
| VrVoxelVertex | В forwarder comment says 40 bytes, но layout требует отдельной проверки: 12 + 12 + 12 + 4 + 1 = 41 байт полей, а Pack=4 обычно даёт sizeof 44 bytes, Material offset = 40 |

В C++ forwarder есть несогласованность: комментарий говорит, что VrVoxelVertex занимает 40 bytes, хотя сумма объявленных полей составляет 41 byte, а 4-byte alignment даёт размер 44 bytes. Это может быть ошибкой комментария/структуры в форвардере. Не читать VrVoxelMesh_GetVertices как массив с guessed stride, пока sizeof и offsets не проверены на точной версии DLL. Для первого интеграционного probe использовать VrVoxelMesh_GetMeshData: он копирует позиции, нормали, материал, исходную cell coordinate, color shift и треугольники в отдельные массивы, не требуя угадывать stride vertex-структуры.

Через GetVertexCount и GetTriangleCount можно определить размеры destination arrays.

У этого протокола есть важное ограничение: triangle indices — ushort. Следовательно, нельзя автоматически передавать один неограниченный mesh. Размеры mesh payload нужно проверять до построения/выгрузки; безопасная единица работы остаётся ограниченной geometry cell / mesh range.

### 3.2. Что говорит ABI, а чего он пока не раскрывает

Достоверно известны:
- наличие отдельного mesh handle;
- кубическая выборка через один numSamples;
- отдельные Content и Material byte buffers;
- отдельный material pass с optional override;
- отдельный native mesh object;
- возможность получить mesh data и освободить/recycle объект.

Не доказаны этим ABI:
- внутренний QEF и способ решения системы;
- точная схема обработки неоднозначных ячеек;
- правила нормализации/градиента внутри native solver;
- поведение на границах двух независимых mesh ranges;
- thread-safety одного native mesh instance;
- точные ограничения для каждой версии DLL.

Не следует объявлять IsoMesher подтверждённым QEF solver только по названию MyDualContouringMesher: C#-класс называет pipeline, но native solver закрыт.

## 4. Подтверждение, что native API можно вызывать без игрового renderer

В публичном проекте [DeepEngineers](https://github.com/bslingerr/DeepEngineers) есть [sculpt_native_check.py](https://github.com/bslingerr/DeepEngineers/blob/main/tools/planet/sculpt_native_check.py).

Скрипт:
1. Проверяет Windows x64.
2. Находит SpaceEngineers/Bin64/VRage.Native.dll.
3. Добавляет Bin64 через os.add_dll_directory.
4. Загружает DLL через ctypes.CDLL.
5. Вызывает VrPlanetShape_Create, VrPlanetShape_GetValue, VrPlanetShape_ReadContentRange и VrPlanetShape_Release.
6. Делает это без запуска Space Engineers, сравнивая native planet provider с независимой эталонной поверхностью.

Это подтверждает автономность **planet shape API** и жизнеспособность модели «локальная Bin64 DLL → прямой native call → собственная проверка». Но это ещё не тест IsoMesher. У него другой объектный контракт, и его надо проверить отдельно.

Этот проект проверяет planet shape API, а не IsoMesher_Calculate; в его опубликованных тестах также нет подтверждённого end-to-end теста native IsoMesher. Поэтому standalone planet вызов доказывает только, что native DLL в принципе можно использовать вне игрового renderer, но не заменяет наш mesher probe.

## 5. Более поздний wrapper API: полезен как подтверждение архитектуры, не как бинарная спецификация SE1

В публичном decompiled project [stpc-org/env__se_dev](https://github.com/stpc-org/env__se_dev) найден более поздний вариант Dual Contouring pipeline:

~~~csharp
VrVoxelMesh mesh = new VrVoxelMesh(voxelStart, voxelEnd, lod);
IsoMesher isoMesher = new IsoMesher(mesh);

isoMesher.Calculate(size3D.X, content, material);
isoMesher.CalculateMaterials(size3D.X, content, material, materialOverride);
~~~

Затем native mesh можно выгрузить через MyIsoMesh.CopyFromNative, который:
- читает native vertex/triangle counts;
- резервирует managed arrays;
- один раз вызывает VrVoxelMesh.GetMeshData;
- переносит positions, normals, materials, cells, color и triangles;
- освобождает native object после копирования.

Это подтверждает, что в более новом поколении VRage mesh handle является самостоятельным native-owned результатом, который можно перевести в обычные managed arrays. Но этот decompiled tree относится к другой версии/поколению движка. Его классы нельзя механически смешивать с историческим SE1 snapshot.

Полезные ссылки:
- [MyDualContouringMesher.cs](https://github.com/stpc-org/env__se_dev/blob/main/VRage.Game/VRage/Voxels/DualContouring/MyDualContouringMesher.cs)
- [MyIsoMesh.cs](https://github.com/stpc-org/env__se_dev/blob/main/VRage.Game/VRage/Voxels/MyIsoMesh.cs)
- [VrMeshExtensions.cs](https://github.com/stpc-org/env__se_dev/blob/main/VRage.Game/VRage/Voxels/Mesh/VrMeshExtensions.cs)

## 6. Возможная интеграция в RimClone

Наиболее перспективный вариант — не ссылаться на весь игровой renderer, а реализовать тонкий x64 P/Invoke слой к native exports.

Предполагаемый pipeline:

~~~text
RimClone voxel storage
    ↓
bounded cubic Content + Material byte arrays
    ↓
VrVoxelMesh_Create(start, end, lod)
    ↓
IsoMesher_Calculate(mesh, N, content, material)
    ↓
IsoMesher_CalculateMaterials(mesh, N, content, material, override)
    ↓
VrVoxelMesh_GetVertexCount / GetTriangleCount
    ↓
VrVoxelMesh_GetMeshData(...)
    ↓
RimClone mesh cache
    ↓
Raylib / Stride GPU upload
    ↓
VrVoxelMesh_Release(mesh)
~~~

### Что нужно сделать в probe

1. Загрузить **совместимую пару** VRage.Native.dll + VRage.NativeWrapper.dll из одной x64 установки SE1. В первую очередь проверить существование native exports через GetProcAddress / dumpbin.
2. Создать native mesh на известном bounded range и LOD.
3. Сгенерировать малый кубический массив Content/Material: сначала одна плоскость, затем сфера. Передавать ровно N³ samples, с тем же layout и iso convention, что использует VRage.
4. Вызвать Calculate и CalculateMaterials.
5. Считать counts и bulk-copy результат через GetMeshData.
6. Проверить finite positions/normals, индексы < vertex count, корректную ориентацию треугольников, bounds и отсутствие пустого результата.
7. Повторить с тем же mesh через Clear/Recycle и проверить, что повторный вызов не оставляет старые вершины/треугольники.
8. Протестировать несколько потоков, используя отдельный native mesh instance на каждый одновременно работающий поток. Пока не доказано обратное, один handle не разделять между потоками.
9. Сравнить время и результат с собственным CPU mesher.

Для первого probe не подключать Stride, clipmap и игровую симуляцию. Он должен только получить vertex/index arrays и сохранить компактный отчёт.

## 7. Совместимость с RimClone / .NET 10

Плюсы:
- нативная DLL x64 может быть загружена x64-процессом;
- C ABI достаточно узкий, чтобы обернуть через DllImport/unsafe pointers;
- результат выгружается в обычную память и не требует использования renderer Space Engineers;
- можно оставить своё storage и свой GPU cache.

Риски:
- API/exports могли измениться в актуальной DLL;
- версии VRage.Native.dll и VRage.NativeWrapper.dll должны совпадать;
- возможны скрытые зависимости native DLL от соседних game DLL;
- нельзя пока гарантировать, что IsoMesher одинаково автономен с PlanetShape;
- .NET wrapper может иметь framework/dependency ограничения. Прямой native P/Invoke потенциально избавляет от них, если экспортный ABI подтверждён;
- native handle и все его output pointers имеют собственный lifecycle. Нельзя хранить указатели после Release/Clear/Recycle;
- ushort indices и кубический вход ограничивают размер одной операции;
- стороннюю игровую DLL не надо автоматически распространять вместе с RimClone. Для публичного дистрибутива отдельно решается вопрос лицензии; локальная ссылка на файлы пользовательской установки — другой сценарий.

## 8. Решение

**Не переписывать Dual Contouring прямо сейчас и не подключать старую x86 DLL.** Следующая проверка должна быть на оригинальной x64 DLL из локальной установки SE1.

Если probe проходит — использовать оригинальный mesher как CPU backend, сохранив собственные storage, revision/hash mesh cache, материализацию GPU buffers, rendering, clipping и editing. Если native библиотека требует слишком много игровых зависимостей или экспорт несовместим, только тогда восстанавливать собственный solver по дополнительному дизассемблированию.

На текущем этапе подтверждён внешний контракт и существование автономных native вызовов, но **успешный вызов IsoMesher ещё не заявляется**.

Текущий x64 game binary не включён в открытый source tree. Для реального дизассемблирования и runtime проверки нужны exports/бинарник из локального Bin64; старый x86 файл из архива нельзя считать заменой.
