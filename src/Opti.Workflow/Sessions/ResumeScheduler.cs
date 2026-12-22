using System.Runtime.Versioning;
using System.Security.Principal;
using System.Xml;
using System.Xml.Linq;
using Opti.Native;

namespace Opti.Workflow.Sessions;

public interface IResumeScheduler
{
    /// <summary>Запросить продолжение при входе; ошибка или отсутствие подтверждения передаются вызывающему коду.</summary>
    void ScheduleOnLogon(string exePath, string arguments);
    void Cancel();
    bool IsScheduled();
}

/// <summary>Доступ к задаче продолжения Opti. Одного имени недостаточно для подтверждения владельца.</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsResumeScheduler : IResumeScheduler
{
    public const string TaskName = @"Opti\Resume";
    private const string MissingTask = "Не удалось подтвердить задачу продолжения Opti.";
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    private static string Account => Environment.UserDomainName + "\\" + Environment.UserName;
    private readonly IProcessRunner _runner;

    public WindowsResumeScheduler() : this(ProcessRunner.Instance) { }
    public WindowsResumeScheduler(IProcessRunner runner) => _runner = runner ?? throw new ArgumentNullException(nameof(runner));

    public void ScheduleOnLogon(string exePath, string arguments)
    {
        if (!string.Equals(exePath, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase) ||
            !Path.IsPathFullyQualified(exePath) || exePath.Contains('"') || exePath.Any(char.IsControl) || arguments != "resume")
            throw new ArgumentException("Допустимо только продолжение в текущей программе.");
        if (IsScheduled()) throw new IOException("Задача продолжения уже существует. Перезапись запрещена.");
        var user = Account;
        var tr = $"\\\"{exePath}\\\" {arguments}";
        var r = _runner.Run("schtasks.exe", $"/Create /TN \"{TaskName}\" /SC ONLOGON /RU \"{user}\" /IT /RL HIGHEST /TR \"{tr}\"");
        Check(r, "Не удалось создать задачу продолжения.");
        if (!IsScheduled()) throw new IOException(MissingTask);
    }

    public void Cancel()
    {
        if (!IsScheduled()) return;
        var result = _runner.Run("schtasks.exe", $"/Delete /F /TN \"{TaskName}\"");
        Check(result, "Не удалось отменить продолжение.");
    }

    public bool IsScheduled()
    {
        // Отсутствие записи и недоступность планировщика — разные состояния. Чужую задачу
        // с тем же именем не удаляем, не заменяем и не считаем подтверждённым продолжением.
        var result = _runner.Run("schtasks.exe", $"/Query /TN \"\\{TaskName}\" /XML /HRESULT");
        if (result.ExitCode is unchecked((int)0x80070002) or unchecked((int)0x80070003)) return false;
        Check(result, MissingTask);
        if (!IsOwned(result.StdOut)) throw new IOException(MissingTask + " Проверьте запись в планировщике Windows.");
        return true;
    }

    private static void Check(ProcessResult r, string message)
    {
        if (!r.Ok) throw new IOException($"{message} Код 0x{r.ExitCode:X8}.");
    }

    private static bool IsCurrentUser(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (string.Equals(value, Account, StringComparison.OrdinalIgnoreCase)) return true;
        if (!OperatingSystem.IsWindows()) return false;
        using var id = WindowsIdentity.GetCurrent();
        return value == id.User?.Value;
    }

    private static bool IsOwned(string xml)
    {
        // Только прежняя запись Opti этого пользователя и этого экземпляра программы.
        // Не допускаем неоднозначных секций или нескольких действий.
        static XElement? Child(XElement? node, string name) => node?.Elements(Ns + name).SingleOrDefault();
        if (string.IsNullOrWhiteSpace(xml) || xml.Contains('\uFFFD')) return false;
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml.TrimStart('\uFEFF')),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 65536 });
            var task = XElement.Load(reader);
            var registration = Child(task, "RegistrationInfo");
            var author = Child(registration, "Author")?.Value;
            var principal = Child(task, "Principals")?.Elements().SingleOrDefault();
            var action = Child(task, "Actions")?.Elements().SingleOrDefault();
            var trigger = Child(task, "Triggers")?.Elements().SingleOrDefault();
            var triggerUser = Child(trigger, "UserId")?.Value;
            return task.Name == Ns + "Task"
                && Child(registration, "URI")?.Value == @"\" + TaskName
                && (author is null || IsCurrentUser(author))
                && principal?.Name == Ns + "Principal" && Child(principal, "GroupId") is null
                && IsCurrentUser(Child(principal, "UserId")?.Value)
                && trigger?.Name == Ns + "LogonTrigger" && (triggerUser is null || IsCurrentUser(triggerUser))
                && Child(trigger, "Enabled")?.Value is null or "true" or "1"
                && Child(Child(task, "Settings"), "Enabled")?.Value is null or "true" or "1"
                && action?.Name == Ns + "Exec" && action.Elements().Count() == 2
                && Child(action, "Command")?.Value is { Length: > 0 } command
                && command.Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)
                && Child(action, "Arguments")?.Value == "resume";
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException) { return false; }
    }
}

public static class RebootHelper
{
    /// <summary>Время последней загрузки системы.</summary>
    public static DateTimeOffset LastBootTime => DateTimeOffset.Now - TimeSpan.FromMilliseconds(Environment.TickCount64);

    /// <summary>Была ли перезагрузка после указанного момента.</summary>
    public static bool RebootedSince(DateTimeOffset moment) => LastBootTime > moment;

    [SupportedOSPlatform("windows")]
    public static void RestartNow(int delaySec = 10) =>
        ProcessRunner.Instance.Run("shutdown.exe", $"/r /t {delaySec} /c \"Opti: перезагрузка для применения настроек. Если программа не открылась после входа, запустите её вручную.\"");
}
