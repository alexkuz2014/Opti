namespace Opti.Native;

/// <summary>Unavailable until an official executable identity, trusted path, signer and adapter association are verified.
/// No production launch or PATH search is provided by this policy.</summary>
public static class NvidiaSmiEvidencePolicy
{
    public const string UnavailableReason =
        "Данные NVIDIA недоступны: не подтверждены доверенный исполняемый файл и соответствие видеокарте.";
}
