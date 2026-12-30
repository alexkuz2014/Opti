using System.Security.Cryptography;

namespace Opti.Workflow.Adaptive;

/// <summary>Concrete cooperative operation over caller-owned immutable in-memory
/// data; one fixed 16 KiB unit. No file/network/process operations or publication.
/// The digest is available only after all units have completed. Internal prototype.</summary>
internal sealed class PassiveCpuDigestWork(ReadOnlyMemory<byte> ownedImmutableBytes) : IPassiveCpuWork, IDisposable
{
    internal const int UnitBytes = 16 * 1024;
    private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private int offset;
    private bool finished;
    public int RemainingUnits => finished ? 0 : (int)((ownedImmutableBytes.Length - (long)offset + UnitBytes - 1) / UnitBytes);

    public int RunUnits(int maximumUnits)
    {
        if (finished || maximumUnits is < 1 or > 16) throw new InvalidOperationException("Invalid digest slice.");
        int count = 0;
        while (count < maximumUnits && offset < ownedImmutableBytes.Length)
        {
            int size = Math.Min(UnitBytes, ownedImmutableBytes.Length - offset);
            hash.AppendData(ownedImmutableBytes.Span.Slice(offset, size));
            offset += size;
            count++;
        }
        return count;
    }

    internal byte[] Finish()
    {
        if (finished || RemainingUnits != 0) throw new InvalidOperationException("Digest incomplete or already retired.");
        finished = true;
        return hash.GetHashAndReset();
    }

    public void Dispose() => hash.Dispose();
}
