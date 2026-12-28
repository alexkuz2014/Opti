# Anti-Stutter — одиночный экспериментальный запрос учёта видеопамяти

Статус: **код подготовлен, нативная работа отключена и не подтверждена**. `NativeVideoMemoryBudgetPort`
входящим вызовом недоступен даже в отдельной экспериментальной сборке; нет UI/CLI-маршрута,
автоматического мониторинга, изменений настроек, подключения к игре или переноса в P3 replay.
Синтетический `VideoMemoryBudgetProbe` проверяет контракт одного запроса. Для чтения разрешено
только локальное продолжение этой отдельной разработки; успешная fake/managed-проверка не
является доказательством чтения реальной видеопамяти.

## Разные API и понятия

* [D3DKMTQueryStatistics](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/d3dkmthk/nf-d3dkmthk-d3dkmtquerystatistics)
  и [D3DKMT_QUERYSTATISTICS](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/d3dkmthk/ns-d3dkmthk-d3dkmt_querystatistics)
  зарезервированы Microsoft для системы. Даже опубликованные имена полей union не делают его
  поддерживаемым пользовательским контрактом. Не используем эти структуры и функцию.
* [IDXGIAdapter3::QueryVideoMemoryInfo](https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_4/nf-dxgi1_4-idxgiadapter3-queryvideomemoryinfo)
  возвращает сведения для вызывающего процесса. Выбор `NodeIndex`/группы выбирает физический
  узел и пул, а не произвольный процесс. Вызов из Opti не является бюджетом игры, даже если
  открыт именно игровой адаптер. [Значения DXGI_QUERY_VIDEO_MEMORY_INFO](https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_4/ns-dxgi1_4-dxgi_query_video_memory_info)
  описывают учёт и бюджет приложения, не реестр физически резидентных ресурсов.
* [D3DKMTQueryVideoMemoryInfo](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/d3dkmthk/nf-d3dkmthk-d3dkmtqueryvideomemoryinfo)
  принимает [D3DKMT_QUERYVIDEOMEMORYINFO](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/d3dkmthk/ns-d3dkmthk-_d3dkmt_queryvideomemoryinfo),
  где явно есть optional-поле `hProcess`, обязательные `hAdapter`, `MemorySegmentGroup`, `PhysicalAdapterIndex`,
  и четыре 64-битных поля ответа. Это кандидат на запрос пары использования/бюджета другого процесса.
  Однако указанная документация не обещает на всех Windows 10/11 WDDM-драйверах семантику чтения чужого
  бюджета, нужные права открытого процесса, соответствие DXGI или наличие функции в конкретном DLL.
  Точная интерпретация `CurrentUsage` как физической резидентности также не документирована здесь.
  Поэтому `NTSTATUS == 0` принимается лишь как неподтверждённая по семантике пара учёта,
  а не `TargetProcessBudgetQuery`. Нулевой бюджет и значение usage больше budget не дают оценки давления.
* Дополнительный кандидат вне этого патча: DXCore `AdapterMemoryUsageByProcessBytes = 3` с
  [входом PID](https://learn.microsoft.com/en-us/windows/win32/api/dxcore_interface/ns-dxcore_interface-dxcoreprocessmemoryqueryinput),
  [проверкой success в выходе](https://learn.microsoft.com/en-us/windows/win32/api/dxcore_interface/ns-dxcore_interface-dxcoreprocessmemoryqueryoutput)
  и [committed/resident](https://learn.microsoft.com/en-us/windows/win32/api/dxcore_interface/ns-dxcore_interface-dxcorememoryusage).
  [Страница enum](https://learn.microsoft.com/en-us/windows/win32/api/dxcore_interface/ne-dxcore_interface-dxcoreadapterstate)
  имеет предупреждение о prerelease и текстовое расхождение с точным типом входа. Microsoft
  [DirectX-Headers](https://github.com/microsoft/DirectX-Headers/blob/main/include/directx/dxcore_interface.h)
  подтверждает три 32-битных параметра (physical adapter index, memory type, PID) и 1-байтовый `bool` результата.
  В x64 это ожидаемо 12 байт входа и 24 байта выхода (включая padding, проверка SDK ещё нужна).
  Эта отдельная операция сообщает dedicated/shared committed/resident, не target budget;
  [DXCoreAdapterMemoryBudget](https://learn.microsoft.com/en-us/windows/win32/api/dxcore_interface/ns-dxcore_interface-dxcoreadaptermemorybudget)
  относится к вызывающему приложению. Проверка [IsQueryStateSupported перед QueryState](https://learn.microsoft.com/en-us/windows/win32/dxcore/dxcore_interface/nf-dxcore_interface-idxcoreadapter-querystate)
  обязательна, общий minimum build DXCore не доказывает наличие нового состояния. Не смешивать
  данные DXCore usage с бюджетом Opti или с D3DKMT usage в единую пару.

`Local`/`NonLocal` — группы памяти относительно GPU. У discrete локальная обычно видеопамять,
нелокальная — доступный GPU системный пул; на UMA local относится к системной памяти,
nonlocal не образует отдельного пула VRAM. См. [DXGI_MEMORY_SEGMENT_GROUP](https://learn.microsoft.com/en-us/windows/win32/api/dxgi1_4/ne-dxgi1_4-dxgi_memory_segment_group),
[D3D12_MEMORY_POOL](https://learn.microsoft.com/en-us/windows/win32/api/d3d12/ne-d3d12_memory_pool)
и [архитектурные свойства конкретного узла](https://learn.microsoft.com/en-us/windows/win32/api/d3d12/ns-d3d12-d3d12_feature_data_architecture1).
Ёмкость из DXGI inventory, бюджет процесса, committed bytes, resident bytes, физические
операции paging/eviction и FPS — отдельные сущности. Не складывать per-process usage в adapter total:
[Microsoft объясняет повторный учёт разделяемых ресурсов](https://devblogs.microsoft.com/directx/gpus-in-the-task-manager/).
Не считаем разность соседних samples доказательством конкретной завершённой операции residency.

## ABI и ограничения одного вызова

Эксперимент использует ожидаемую Windows x64 little-endian раскладку: `HANDLE` размер 8,
32-битные adapter handle и group, четыре 64-битных значения, 32-битный physical index. Для
`QueryVideoMemoryPacket` ожидаются смещения 0/8/12/16/24/32/40/48 и размер 56. У D3DKMT порядок
`CurrentReservation` / `AvailableForReservation` отличается от DXGI. `OpenAdapterPacket` ожидается
12 байт, `CloseAdapterPacket` 4. Managed проверки размера/смещений — лишь проверка декларации,
не ABI Windows SDK; открытие/закрытие используют только [точный LUID](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/d3dkmthk/nf-d3dkmthk-d3dkmtopenadapterfromluid)
и [полученный handle](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/d3dkmthk/nf-d3dkmthk-d3dkmtcloseadapter).
Отдельная Windows проверка `sizeof`/`offsetof`, экспортов официальной DLL и согласованной версии
SDK/WDDM обязательна. Нет x86/ARM64/WOW64 fallback.

Вход: идентичность `{PID, CreationToken}` из независимо проверенного целевого процесса, определённый
render LUID и physical node (с явно известной границей count), конкретная группа, привязка
render-наблюдения к тому же target/часам и интервалу. Обязательное условное подтверждение одного
вызова в экспериментальном контракте; не является UI consent или нативной авторизацией. Разделяем
adapter handle, LUID, physical node и номер GPU в интерфейсе. Не определяем render GPU через монитор,
нулевой индекс или предпочтительный адаптер, не берём PID Opti, не подменяем текущим процессом.

Открывается один exact process lease с минимальным набором прав для проверки идентичности:
`PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE`. [GetProcessId](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-getprocessid)
и [GetProcessTimes](https://learn.microsoft.com/en-us/windows/win32/api/processthreadsapi/nf-processthreadsapi-getprocesstimes)
проверяют числовой PID и точный FILETIME создания, проверяется состояние живого процесса до и после
запроса по тому же handle. [Права процесса](https://learn.microsoft.com/en-us/windows/win32/procthread/process-security-and-access-rights)
и возможность отказа учитываются; права для D3DKMT не предполагаем. Нет `VM_READ`, `ALL_ACCESS`,
эскалации, внедрения, расширения прав при отказе. Не используем optional null/pseudo/self handle.
Полученные leases освобождаются по одному разу, adapter перед process; возвращённый D3DKMT close status
проверяется, process SafeHandle освобождается (его managed `IsClosed` не независимый OS receipt).
Не закрываем неподтверждённые или чужие graphics handles. Не повторяем запрос и не запускаем цикл.
Никакие методы reservation, commit/trim/evict не вызываются.

[QPC](https://learn.microsoft.com/en-us/windows/win32/sysinfo/acquiring-high-resolution-time-stamps)
измеряет две границы вызова без догадки о точном моменте получения значения. Одна частота ещё не
устанавливает общее происхождение часов; instance/domain должен быть подтверждён независимо.
Ранее начатый ETW-контроллер указывает `ClientContext=1`, но в native consumer требуется
[PROCESS_TRACE_MODE_RAW_TIMESTAMP](https://learn.microsoft.com/en-us/windows/win32/api/evntcons/ns-evntcons-event_header)
и проверенный заголовок/временная область, иначе поля ETW могут быть преобразованы в системное время.
Нет конвертации незнакомых relative/UTC/import часов в QPC по предположению.
Обе границы должны попадать в exact capture и render windows, не регрессировать и не превышать
заранее выбранную максимальную ширину. Это критерий пригодности результата, а не обещание
дедлайна ОС или прерывания P/Invoke. Отмена после начала запроса не оставляет acquisition без cleanup.

## Проверка и следующая граница

Unit tests проверяют только managed layout и fake port: exact identity/LUID/physical node/group,
разные clock domains, границы окна, отсутствие fallback, один вызов, отказ/отмену/несостоявшуюся
очистку и отсутствие положительного вывода даже при успешной fake accounting pair. Подтверждённых
реальных `CurrentUsage`/`Budget` не получено; код наружу не отдаёт ничего по умолчанию. Внутренний
sample сохраняет идентичность/узел/скобку времени, чтобы нельзя было приписать значения другой цели;
PID/LUID/FILETIME не экспортируются в пользовательскую сводку или журнал.

В текущем Opti `DxgiNative.GetAdapters` уже возвращает capacity и LUID, `HagsNative` открывает
адаптер по LUID для отдельной read-only capability, `WmiStutterSampler` собирает CPU/ОЗУ/диск/IO;
ни один не подтверждает target budget/residency. В `NativeDxgiProviderPlan` уже имеется образец
проверки живого экземпляра процесса; это ещё не подтверждённый consumer/render mapping.
`GpuReplayEvidenceGate` остаётся synthetic-only и не получает этот sample.

Следующий этап отдельно согласованной изолированной Windows-проверки: фактические SDK offsets и
экспорты; supported ОС/WDDM/security context, точное подтверждение смысла peer-process значений
на безвредном контролируемом приложении, отказ при недоступном процессе и отличия от self-query;
render LUID/node binding, UMA/discrete/hybrid и QPC same-clock consumer. При отсутствии доказательства
target budget остаётся unknown; не переходить к резервной ёмкости адаптера. Даже полученная пара
не доказывает непрерывное давление, потерю кадров или источник фриза, не подтверждает paging events,
не даёт действия оптимизации. До выполнения проверки hard gate остаётся `false`.
