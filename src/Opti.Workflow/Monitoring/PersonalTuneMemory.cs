using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Opti.Workflow.Monitoring;

// Public, safe receipt disposition. No performance profile can be retained from current
// settings-only rechecks. None of these states authorizes an action or a background service.
public enum PersonalTuneMemoryDisposition
{
    NotRetainedRecheckNeedsReview, NotRetainedNativeTargetCaptureUnavailable,
}

// The future positive path is deliberately internal. There is NO production native receipt
// producer, key provisioning, automatic writer, or recall-to-Apply adapter in this version.
internal enum PersonalTunePowerSource { Unknown, Ac, Battery }
internal enum PersonalTuneDisplayMode { Unknown, Windowed, Borderless, Exclusive }
[Flags]
internal enum PersonalTuneProtectedWorkloads { None=0, ActiveBrowser=1, RemoteSession=2, Audio=4, RecordingStreaming=8, GamePlatform=16, OtherUserWork=32, All=63 }
internal enum PersonalTuneEvidenceSource { Unknown, Imported, MonitorAll, Synthetic, VerifiedNativeTarget }
internal enum PersonalTuneEffect { Unknown, WithinNoise, Worse, BetterBeyondNoise }
internal enum PersonalTuneRetention { OptInRequired, UnsupportedEvidence, UnconfirmedTrial, CapacityReached, ReadyForExplicitLocalSave }
internal enum PersonalTuneRecall { OptInRequired, InvalidRecord, Revoked, Expired, DifferentTarget, ConditionsChanged, ReviewExactMatch }

/// <summary>Local pseudonymous keys only. Never serialize into an exported/DEV report.</summary>
internal sealed record PersonalTuneContext(string TargetKey, string ConditionsKey)
{
    internal bool IsValid => PersonalTuneMemoryPolicy.ValidToken(TargetKey) && PersonalTuneMemoryPolicy.ValidToken(ConditionsKey);

    // Inputs are opaque, locally verified identity/settings tokens, not process names, paths, PIDs,
    // account IDs or arbitrary imported strings. Future producer must use a stable local secret
    // (not included in DEV/HTML) and collect only these necessary conditions after opt-in.
    internal static PersonalTuneContext? Create(ReadOnlySpan<byte> localSecret, string targetToken,
        string deviceToken, string driverToken, int osBuild, PersonalTunePowerSource power,
        string powerPolicyToken, int width, int height, int refreshMilliHz, PersonalTuneDisplayMode displayMode,
        string targetSettingsToken, string comparableSceneToken, PersonalTuneProtectedWorkloads protectedWorkloads)
    {
        if (localSecret.Length != 32 || !PersonalTuneMemoryPolicy.ValidToken(targetToken)
            || !PersonalTuneMemoryPolicy.ValidToken(deviceToken) || !PersonalTuneMemoryPolicy.ValidToken(driverToken)
            || !PersonalTuneMemoryPolicy.ValidToken(powerPolicyToken) || !PersonalTuneMemoryPolicy.ValidToken(targetSettingsToken)
            || !PersonalTuneMemoryPolicy.ValidToken(comparableSceneToken) || osBuild is < 1 or > 1_000_000
            || power != PersonalTunePowerSource.Ac || width is < 1 or > 32768 || height is < 1 or > 32768
            || (protectedWorkloads & ~PersonalTuneProtectedWorkloads.All) != 0
            || refreshMilliHz is < 1 or > 2_000_000 || displayMode is not (PersonalTuneDisplayMode.Windowed or PersonalTuneDisplayMode.Borderless or PersonalTuneDisplayMode.Exclusive)) return null;
        // Fixed-length tokens and invariant integers make the domain-separated encoding unambiguous.
        static string Hash(ReadOnlySpan<byte> secret,string text) => Convert.ToHexStringLower(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(text)));
        var target = Hash(localSecret,"opti-tune-target-v1|" + targetToken + "|" + deviceToken);
        var conditions = Hash(localSecret,FormattableString.Invariant(
            $"opti-tune-conditions-v1|{deviceToken}|{driverToken}|{osBuild}|{(int)power}|{powerPolicyToken}|{width}|{height}|{refreshMilliHz}|{(int)displayMode}|{targetSettingsToken}|{comparableSceneToken}|{(int)protectedWorkloads}"));
        return new(target,conditions);
    }
}

// This is an internal, trusted FUTURE adapter contract, not evidence supplied by files, UI or public APIs.
// A real adapter must validate these facts at the owned capture/journal boundary. No such adapter is connected.
internal sealed record PersonalTuneVerifiedTrial(AdaptiveSettingKind Setting, PersonalTuneEvidenceSource Source,
    PersonalTuneContext? BeforeContext, PersonalTuneContext? AfterContext, DateTimeOffset BeforeUtc, DateTimeOffset AfterUtc,
    bool SameOwnedTarget, bool IndependentCompleteBeforeAfter, bool ComparableQuality, PersonalTuneEffect Effect,
    bool SettingReadbackVerified, bool OriginalJournalled, bool VerifiedRestoreAvailable, bool ProtectedWorkloadPreserved,
    bool ConsentScopeMatches, bool RequiresReview, bool PendingReboot);

/// <summary>Versioned, immutable local record, intentionally containing no values to apply or raw measurement data.</summary>
internal sealed record PersonalTuneMemoryEntry(int SchemaVersion, Guid ProfileId, PersonalTuneContext Context,
    AdaptiveSettingKind Setting, DateTimeOffset SavedUtc, DateTimeOffset ExpiresUtc);
internal sealed record PersonalTuneMemoryRevocation(int SchemaVersion, Guid ProfileId, DateTimeOffset RevokedUtc);
internal sealed record PersonalTuneRetentionDecision(PersonalTuneRetention Status, PersonalTuneMemoryEntry? Entry);

internal static class PersonalTuneMemoryPolicy
{
    internal const int Version = 1;
    internal const int MaximumProfiles = 16;
    internal static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);
    private static readonly TimeSpan CompletionAge = TimeSpan.FromMinutes(10), MaximumTrialSpan = TimeSpan.FromHours(2);
    internal static bool ValidToken(string? token) => token is { Length:64 } && token.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    internal static bool ValidTime(DateTimeOffset t) => t.Offset == TimeSpan.Zero && t.Year is >= 2000 and <= 2100;
    internal static bool ValidSetting(AdaptiveSettingKind kind) => kind is AdaptiveSettingKind.DisplayRefresh or AdaptiveSettingKind.GameMode or AdaptiveSettingKind.WindowedOptimizations;

    internal static PersonalTuneRetentionDecision ReviewForRetention(PersonalTuneVerifiedTrial? trial, bool explicitRememberConsent, DateTimeOffset now, int retainedProfileCount)
    {
        if (!explicitRememberConsent) return new(PersonalTuneRetention.OptInRequired,null);
        if (trial?.Source != PersonalTuneEvidenceSource.VerifiedNativeTarget) return new(PersonalTuneRetention.UnsupportedEvidence,null);
        if (retainedProfileCount == MaximumProfiles) return new(PersonalTuneRetention.CapacityReached,null);
        if (retainedProfileCount is < 0 or > MaximumProfiles) return new(PersonalTuneRetention.UnconfirmedTrial,null);
        if (!ValidTime(now) || !ValidTime(trial.BeforeUtc) || !ValidTime(trial.AfterUtc)
            || trial.BeforeUtc >= trial.AfterUtc || trial.AfterUtc - trial.BeforeUtc > MaximumTrialSpan
            || trial.AfterUtc > now || now - trial.AfterUtc > CompletionAge || now > new DateTimeOffset(2100,12,1,0,0,0,TimeSpan.Zero)
            || !ValidSetting(trial.Setting) || trial.BeforeContext is not { IsValid:true } context
            || trial.AfterContext != context || !trial.SameOwnedTarget || !trial.IndependentCompleteBeforeAfter || !trial.ComparableQuality
            || trial.Effect != PersonalTuneEffect.BetterBeyondNoise || !trial.SettingReadbackVerified
            || !trial.OriginalJournalled || !trial.VerifiedRestoreAvailable || !trial.ProtectedWorkloadPreserved || !trial.ConsentScopeMatches
            || trial.RequiresReview || trial.PendingReboot)
            return new(PersonalTuneRetention.UnconfirmedTrial,null);
        return new(PersonalTuneRetention.ReadyForExplicitLocalSave,
            new(Version,Guid.NewGuid(),context,trial.Setting,now,now+Lifetime));
    }

    internal static bool ValidEntry(PersonalTuneMemoryEntry? entry) => entry is not null && entry.SchemaVersion == Version
        && entry.ProfileId != Guid.Empty && entry.Context is { IsValid:true } && ValidSetting(entry.Setting)
        && ValidTime(entry.SavedUtc) && ValidTime(entry.ExpiresUtc) && entry.ExpiresUtc > entry.SavedUtc && entry.ExpiresUtc-entry.SavedUtc == Lifetime;

    internal static PersonalTuneRecall ReviewRecall(PersonalTuneMemoryEntry? entry, PersonalTuneContext? current,
        PersonalTuneMemoryRevocation? revocation, bool currentlyOptedIn, DateTimeOffset now)
    {
        if (!currentlyOptedIn) return PersonalTuneRecall.OptInRequired;
        if (!ValidEntry(entry) || !ValidTime(now) || now < entry!.SavedUtc || current is not { IsValid:true }) return PersonalTuneRecall.InvalidRecord;
        if (revocation is not null)
        {
            if (revocation.SchemaVersion != Version || revocation.ProfileId != entry.ProfileId || !ValidTime(revocation.RevokedUtc)
                || revocation.RevokedUtc < entry.SavedUtc || revocation.RevokedUtc > now) return PersonalTuneRecall.InvalidRecord;
            return PersonalTuneRecall.Revoked;
        }
        if (now >= entry.ExpiresUtc) return PersonalTuneRecall.Expired;
        if (entry.Context.TargetKey != current.TargetKey) return PersonalTuneRecall.DifferentTarget;
        if (entry.Context.ConditionsKey != current.ConditionsKey) return PersonalTuneRecall.ConditionsChanged;
        // Even exact matching evidence can only propose re-review and fresh consent, never Apply/rollback.
        return PersonalTuneRecall.ReviewExactMatch;
    }
}

/// <summary>Strict bounded persistence format for a future, explicitly authorized local store.
/// No IO, automatic key creation, history scan, import to workflow, or production writer.</summary>
internal static class PersonalTuneMemoryCodec
{
    internal const int MaximumRecordBytes=2048;
    // A strict authenticated envelope detects ordinary local corruption or unrelated/imported bytes.
    // The future protected installation key never belongs to HTML/DEV/report data. This is not a
    // defence against a party already able to read the private key or replace the running application.
    private static byte[] Payload(PersonalTuneMemoryEntry entry)=>JsonSerializer.SerializeToUtf8Bytes(new {
        schemaVersion=entry.SchemaVersion,profileId=entry.ProfileId.ToString("N"),targetKey=entry.Context.TargetKey,
        conditionsKey=entry.Context.ConditionsKey,setting=entry.Setting.ToString(),savedUtc=entry.SavedUtc,expiresUtc=entry.ExpiresUtc });
    private static byte[] Payload(PersonalTuneMemoryRevocation entry)=>JsonSerializer.SerializeToUtf8Bytes(new {
        schemaVersion=entry.SchemaVersion,profileId=entry.ProfileId.ToString("N"),revokedUtc=entry.RevokedUtc });
    private static byte[] Mac(ReadOnlySpan<byte> secret,string domain,byte[] payload)=>HMACSHA256.HashData(secret,
        Encoding.UTF8.GetBytes(domain+"|"+Convert.ToBase64String(payload)));
    private static bool MatchesMac(JsonElement root,ReadOnlySpan<byte> secret,string domain,byte[] payload)
    {
        var value=root.GetProperty("mac").GetString();
        return PersonalTuneMemoryPolicy.ValidToken(value) && CryptographicOperations.FixedTimeEquals(Convert.FromHexString(value!),Mac(secret,domain,payload));
    }

    internal static byte[] Serialize(PersonalTuneMemoryEntry entry,ReadOnlySpan<byte> localSecret)
    {
        if (localSecret.Length!=32 || !PersonalTuneMemoryPolicy.ValidEntry(entry)) throw new InvalidDataException("Invalid local tune memory receipt.");
        var data=JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion=entry.SchemaVersion, profileId=entry.ProfileId.ToString("N"),
            targetKey=entry.Context.TargetKey, conditionsKey=entry.Context.ConditionsKey, setting=entry.Setting.ToString(),
            savedUtc=entry.SavedUtc, expiresUtc=entry.ExpiresUtc,mac=Convert.ToHexStringLower(Mac(localSecret,"opti-tune-profile-v1",Payload(entry))) });
        if (data.Length > MaximumRecordBytes) throw new InvalidDataException("Local record size exceeded.");
        return data;
    }

    internal static PersonalTuneMemoryEntry? Read(ReadOnlyMemory<byte> bytes,ReadOnlySpan<byte> localSecret)
    {
        if (localSecret.Length!=32 || bytes.Length is 0 or > MaximumRecordBytes) return null;
        try
        {
            using var json=JsonDocument.Parse(bytes,new JsonDocumentOptions { MaxDepth=2 });
            var root=json.RootElement;
            if (!ExactKeys(root,["schemaVersion","profileId","targetKey","conditionsKey","setting","savedUtc","expiresUtc","mac"])
                || !root.GetProperty("schemaVersion").TryGetInt32(out int version)
                || !Guid.TryParseExact(root.GetProperty("profileId").GetString(),"N",out var id)
                || !Enum.TryParse<AdaptiveSettingKind>(root.GetProperty("setting").GetString(),ignoreCase:false,out var kind)
                || root.GetProperty("setting").GetString() != kind.ToString()
                || !root.GetProperty("savedUtc").TryGetDateTimeOffset(out var saved)
                || !root.GetProperty("expiresUtc").TryGetDateTimeOffset(out var expires)) return null;
            var target=root.GetProperty("targetKey").GetString(); var conditions=root.GetProperty("conditionsKey").GetString();
            if (target is null || conditions is null) return null;
            var entry=new PersonalTuneMemoryEntry(version,id,new(target,conditions),kind,saved,expires);
            return PersonalTuneMemoryPolicy.ValidEntry(entry) && MatchesMac(root,localSecret,"opti-tune-profile-v1",Payload(entry)) ? entry : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException) { return null; }
    }

    internal static byte[] SerializeRevocation(PersonalTuneMemoryRevocation revocation,ReadOnlySpan<byte> localSecret)
    {
        if (localSecret.Length!=32 || revocation.SchemaVersion != PersonalTuneMemoryPolicy.Version || revocation.ProfileId == Guid.Empty
            || !PersonalTuneMemoryPolicy.ValidTime(revocation.RevokedUtc)) throw new InvalidDataException("Invalid local revocation receipt.");
        return JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion=revocation.SchemaVersion,
            profileId=revocation.ProfileId.ToString("N"),revokedUtc=revocation.RevokedUtc,
            mac=Convert.ToHexStringLower(Mac(localSecret,"opti-tune-revocation-v1",Payload(revocation))) });
    }

    internal static PersonalTuneMemoryRevocation? ReadRevocation(ReadOnlyMemory<byte> bytes,ReadOnlySpan<byte> localSecret)
    {
        if (localSecret.Length!=32 || bytes.Length is 0 or > MaximumRecordBytes) return null;
        try
        {
            using var json=JsonDocument.Parse(bytes,new JsonDocumentOptions { MaxDepth=2 });
            var root=json.RootElement;
            if (!ExactKeys(root,["schemaVersion","profileId","revokedUtc","mac"]) || !root.GetProperty("schemaVersion").TryGetInt32(out int version)
                || version != PersonalTuneMemoryPolicy.Version || !Guid.TryParseExact(root.GetProperty("profileId").GetString(),"N",out var id)
                || id == Guid.Empty || !root.GetProperty("revokedUtc").TryGetDateTimeOffset(out var revoked) || !PersonalTuneMemoryPolicy.ValidTime(revoked)) return null;
            var entry=new PersonalTuneMemoryRevocation(version,id,revoked);
            return MatchesMac(root,localSecret,"opti-tune-revocation-v1",Payload(entry)) ? entry : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException) { return null; }
    }

    private static bool ExactKeys(JsonElement root,string[] keys) => root.ValueKind == JsonValueKind.Object
        && root.EnumerateObject().Select(p=>p.Name).Order(StringComparer.Ordinal).SequenceEqual(keys.Order(StringComparer.Ordinal),StringComparer.Ordinal);
}
