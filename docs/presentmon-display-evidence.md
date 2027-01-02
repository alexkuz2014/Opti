# Задержки показа в записях PresentMon

Opti не подставляет одну оценку задержки вместо другой. Ни одна из этих
величин не замеряет время от физического нажатия до реакции монитора.

| Поле CSV | Точка отсчёта | Поле JSON сессии, в миллисекундах |
| --- | --- | --- |
| DisplayLatency | Начало кадра на ЦП | avgFrameStartToDisplayMs |
| MsUntilDisplayed | Вызов Present() | avgPresentCallToDisplayMs |

Для каждого показателя отдельно нужны пригодные данные всех кадров выбранной
цепочки после прогрева. При нескольких одноимённых столбцах Opti не выбирает
значение по их порядку. Старый алиас MsDisplayLatency сам по себе не
подтверждает точку отсчёта и не записывается как новый показатель.
Поле presentMonDisplayColumns отмечает только однозначные заголовки
displayLatency и msUntilDisplayed, не версию сборщика и не наличие значений
во всех строках. Если CSV содержит Dropped, строка даёт задержку показа только
при одном таком столбце и значении 0. При другом или отсутствующем значении
задержка не учитывается, а пригодный интервал между вызовами Present() сохраняется.
Форматы без Dropped обрабатываются как прежде.

Opti использует только MsBetweenPresents как интервалы между вызовами Present().
PresentMon 2.3.1 при запуске с параметрами Opti записывает MsBetweenPresents и
MsUntilDisplayed, но не DisplayLatency. Явный режим --v2_metrics выдаёт FrameTime
и DisplayLatency, но не MsBetweenPresents: такой CSV пока не поддерживается для
прогона Opti.
FrameTime, CPUFrameTime и время между показанными кадрами не заменяют интервалы
между вызовами Present(). Тестовый CSV с обоими заголовками задержки проверяет
независимость показателей, а не утверждает, что обычный запуск создаёт такой CSV.

Поле avgDisplayLatencyMs из старой сессии остаётся в JSON без изменения.
По нему нельзя определить точку отсчёта даже при источнике PresentMon. Новые
замеры его не записывают. Полный HTML-отчёт показывает подтверждённые заголовком
показатели PresentMon разными строками, не рассчитывает изменения задержки и
не показывает старое неоднозначное число. Сокращённый HTML их не включает.

## Просмотр внешнего CSV --v2_metrics

Для уже записанного локального файла: `opti-cli presentmon-evidence "capture.csv"`.
Команда не запускает сборщик и не создаёт сессию. Она печатает отдельный
JSON `kind: opti-presentmon-v2-evidence`, `schemaVersion: 1`. Ни этот JSON,
ни его строки не являются замером Opti и не подходят для `opti-cli compare`.
Классический или смешанный CSV на этом входе отклоняется.

Каждой строке соответствуют CPU-длительности `cpuFrameTimeMs`, `cpuBusyMs` и
`cpuWaitMs` в миллисекундах. FrameTime берётся напрямую из CSV: Opti не
пересчитывает его из двух других округлённых столбцов, не делает из него
интервалы между вызовами Present() и не считает FPS. Для отсчёта часов
экспортируется только распознанный заголовок; например, CPUStartTime у
PresentMon 2.3.1 бывает в секундах или в миллисекундах под одним именем.

`cpuStartToDisplayMs` и `displayedTimeMs` появляются, только когда обе
длительности в строке положительны. Статус показывает причину отсутствия пары:
`NotTracked` (нет обоих столбцов), `Missing` (две отметки NA),
`Incomplete` (известно только одно значение), `Zero` (одно или оба равны нулю).
Вывод сообщает число строк, включая нулевые значения FrameTime и строки без
подтверждённой пары показа. Средних, дельты и вердикта этот режим не выдаёт.

Дополнительные поля JSON не меняют исходные значения строк. `reportedFrameLabel`
сохраняет только распознанную метку необязательного столбца `FrameType`:
`ApplicationOrUnclassified`, `DriverOrSdkGenerated`, `Repeated`, `Unknown`,
`NotTracked` (столбца нет). Обычная сборка PresentMon выводит `Application`
также для `NotSet` и `Repeated`, поэтому даже метка Application **не доказывает**,
что кадр отрисован приложением. Для генерации распознаются только фиксированные
метки, подтверждённые в официальном выводе (Intel XeSS-FG, AMD AFMF, AMD FSR-FG);
неизвестный текст не экспортируется. `streamCoverage` считает строки каждой
категории и строки с измеренной парой показа отдельно для каждого локального
номера цепочки; это не количество уникальных кадров и не FPS.

`reportedLossCoverage` отдельно описывает необязательные снимки общих счётчиков
`EtwEventsLost`, `EtwBuffersLost`, `OverflowedPresents` по всему CSV, если
источник экспортировал их. `ReportedPositive` означает хотя бы одну строку
с положительным известным счётчиком; повторяющиеся значения не суммируются.
`SampledZerosOnly` означает, что во всех прочитанных строках все три счётчика
были известны и равны нулю; это **не доказательство полной записи, отсутствия
потерь, завершения и drain**. Частичные/нечисловые поля без положительного
счётчика дают `Unknown`, а отсутствие всех трёх столбцов — `NotTracked`.
Дубли заголовков по-прежнему отклоняются. Ни значения счётчиков, ни произвольные
метки не экспортируются; количество строк в этих категориях — не число
потерянных событий и не показатель отдельного процесса. Никакого захвата,
автоматической оптимизации или доказательства эффекта из этих полей нет.

Источники: [вывод FrameType PresentMon v2.3.1](https://github.com/GameTechDev/PresentMon/blob/v2.3.1/PresentMon/CsvOutput.cpp#L33-L54),
[официальные определения FrameType и современный формат](https://github.com/GameTechDev/PresentMon/blob/main/README-ConsoleApplication.md),
[вывод современных FrameType и ETW-статуса](https://github.com/GameTechDev/PresentMon/blob/main/PresentMon/CsvOutput.cpp).

`stream` — порядковый номер сочетания имени процесса, PID и адреса цепочки
внутри одного файла. Сами идентификаторы, время, путь к файлу и прочие
столбцы в JSON не входят. Порядок строк сохраняется; при ошибке формата или
превышении 32 МиБ либо 100 000 строк команда возвращает код 2 без частичного JSON.

Источники: [определения полей CSV](https://github.com/GameTechDev/PresentMon/blob/v2.3.1/README-ConsoleApplication.md),
[формат вывода PresentMon 2.3.1](https://github.com/GameTechDev/PresentMon/blob/v2.3.1/PresentMon/CsvOutput.cpp#L287-L338),
[значения Dropped в старом формате](https://github.com/GameTechDev/PresentMon/blob/v2.3.1/PresentMon/CsvOutput.cpp#L61-L68),
[параметры запуска по умолчанию](https://github.com/GameTechDev/PresentMon/blob/v2.3.1/PresentMon/CommandLine.cpp#L394-L408),
[отсчёт от Present()](https://github.com/GameTechDev/PresentMon/blob/v2.3.1/PresentMon/OutputThread.cpp#L289-L297)
и [от начала кадра на ЦП](https://github.com/GameTechDev/PresentMon/blob/v2.3.1/PresentMon/OutputThread.cpp#L461-L469).

Структура этого внешнего формата сверена с [эталонным CSV PresentMon 2.3.1](https://github.com/GameTechDev/PresentMon/blob/v2.3.1/Tests/Gold/test_case_0_v2.csv) и [записью значений](https://github.com/GameTechDev/PresentMon/blob/v2.3.1/PresentMon/CsvOutput.cpp#L482-L531).
