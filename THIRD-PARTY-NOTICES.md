# Сторонние компоненты

Основные сторонние компоненты Opti. Это обзор, не полный комплект распространяемых уведомлений и не подтверждение права на каждый возможный бинарный файл. Прежде чем распространять точную сборку, сверяйте её манифест, исходные пакеты, тексты лицензий и условия отдельных Windows-компонентов.

| Компонент | Лицензия | Назначение |
|---|---|---|
| .NET 10 Runtime, WPF, System.Management, System.Diagnostics.EventLog | MIT-декларации большинства пакетов; отдельные условия упакованного Windows runtime и WPF/SDK | Платформа, интерфейс, WMI, журнал событий |
| Microsoft.Diagnostics.Tracing.TraceEvent | MIT-декларация пакета; права отдельных нативных DIA/KernelTraceControl требуют проверки | Старые ETW-записи (не включается в guarded 2.2.0-preview) |
| Microsoft.Data.Sqlite | MIT | Журнал изменений |
| SQLitePCLRaw | Apache-2.0 | Нативная обвязка SQLite |
| SQLite | Public Domain | База журнала |
| Vortice.Windows (DXGI, Direct3D11, D3DCompiler) | MIT | DXGI, синтетический тест D3D11 |
| SharpGen.Runtime | MIT | Обвязка Vortice |
| CommunityToolkit.Mvvm | MIT | MVVM в интерфейсе |
| xUnit (только тесты) | Apache-2.0 | Тесты |

## PresentMon (необязательно, только командная строка)

Если рядом с `opti-cli.exe` лежит `PresentMon*.exe` (проект Intel / GameTechDev, лицензия MIT, https://github.com/GameTechDev/PresentMon), команда `opti-cli measure --mode presentmon` использует его как вспомогательную программу. В состав Opti PresentMon не входит.

## Windows и однофайловые пакеты

Для точного self-contained EXE учитывайте [официальный перечень лицензий .NET на Windows](https://github.com/dotnet/core/blob/main/license-information-windows.md), [Microsoft .NET Library License](https://dotnet.microsoft.com/en-us/dotnet_library_license.htm) и [Windows SDK License](https://learn.microsoft.com/en-us/legal/windows-sdk/license), а не только MIT-декларацию NuGet. Framework-dependent сборка получает установленный Desktop Runtime от системы и может исключать эти DLL, но состав оставшегося apphost/пакетов проверяется по фактическим байтам. Для Apache-2.0 компонентов сохраняйте полный применимый текст и уведомления. Публичный выпуск должен сопровождаться точным комплектом проверенных лицензий и условий; обзор выше не заменяет его.
