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

Источники: [определения полей CSV](https://github.com/GameTechDev/PresentMon/blob/v2.3.1/README-ConsoleApplication.md),
[формат вывода PresentMon 2.3.1](https://github.com/GameTechDev/PresentMon/blob/v2.3.1/PresentMon/CsvOutput.cpp#L287-L338),
[значения Dropped в старом формате](https://github.com/GameTechDev/PresentMon/blob/v2.3.1/PresentMon/CsvOutput.cpp#L61-L68),
[параметры запуска по умолчанию](https://github.com/GameTechDev/PresentMon/blob/v2.3.1/PresentMon/CommandLine.cpp#L394-L408),
[отсчёт от Present()](https://github.com/GameTechDev/PresentMon/blob/v2.3.1/PresentMon/OutputThread.cpp#L289-L297)
и [от начала кадра на ЦП](https://github.com/GameTechDev/PresentMon/blob/v2.3.1/PresentMon/OutputThread.cpp#L461-L469).
