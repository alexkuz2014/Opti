namespace Opti.Native;

public enum WorkingSetRequestOutcome { Refused, Unconfirmed, Accepted }

/// <summary>Один проверенный экземпляр. Читает только размер рабочего набора, не содержимое памяти.</summary>
public interface IWorkingSetTrimTarget : IDisposable
{
    BackgroundFocusProcess Identity { get; }
    long? ReadWorkingSetBytes();
    WorkingSetRequestOutcome RequestTrim();
}
