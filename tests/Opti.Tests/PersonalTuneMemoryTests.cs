using System.Text;
using Opti.Workflow.Monitoring;

namespace Opti.Tests;

/// <summary>Synthetic policy/codec only. No native capture, device identity, file store, or real settings.</summary>
public sealed class PersonalTuneMemoryTests
{
    private static readonly byte[] Key=Enumerable.Range(1,32).Select(i=>(byte)i).ToArray();
    private static readonly DateTimeOffset Now=new(2031,1,1,0,0,0,TimeSpan.Zero);
    private static string Token(char c)=>new(c,64);
    private static PersonalTuneContext? Context(int os=26100,char driver='c',int refresh=165000,
        PersonalTuneProtectedWorkloads workloads=PersonalTuneProtectedWorkloads.All,PersonalTunePowerSource power=PersonalTunePowerSource.Ac) =>
        PersonalTuneContext.Create(Key,Token('a'),Token('b'),Token(driver),os,power,Token('d'),1920,1080,refresh,
            PersonalTuneDisplayMode.Borderless,Token('e'),Token('f'),workloads);

    private static PersonalTuneVerifiedTrial Trial()=>new(AdaptiveSettingKind.GameMode,PersonalTuneEvidenceSource.VerifiedNativeTarget,Context(),Context(),
        Now.AddMinutes(-5),Now.AddMinutes(-1),true,true,true,PersonalTuneEffect.BetterBeyondNoise,true,true,true,true,true,false,false);

    [Fact]
    public void StableOpaqueContextSeparatesDriverOsDisplayAndProtectedWorkloadDrift()
    {
        var first=Assert.IsType<PersonalTuneContext>(Context());
        Assert.Equal(first,Context());
        Assert.NotEqual(first,Context(os:26101));Assert.NotEqual(first,Context(driver:'9'));Assert.NotEqual(first,Context(refresh:144000));
        Assert.NotEqual(first,Context(workloads:PersonalTuneProtectedWorkloads.ActiveBrowser));
        Assert.Equal(first.TargetKey,Context(driver:'9')!.TargetKey);
        Assert.Null(Context(power:PersonalTunePowerSource.Battery));
        Assert.DoesNotContain(Token('a'),first.TargetKey);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void NonNativeSourceNeverOffersRetention(int source)
    {
        var result=PersonalTuneMemoryPolicy.ReviewForRetention(Trial() with {Source=(PersonalTuneEvidenceSource)source},true,Now,0);
        Assert.Equal(PersonalTuneRetention.UnsupportedEvidence,result.Status);Assert.Null(result.Entry);
    }

    [Fact]
    public void OnlyExplicitComparableBeneficialReversibleOwnedTrialMayProduceFutureRecord()
    {
        var trial=Trial();
        Assert.Equal(PersonalTuneRetention.OptInRequired,PersonalTuneMemoryPolicy.ReviewForRetention(trial,false,Now,0).Status);
        Assert.Equal(PersonalTuneRetention.CapacityReached,PersonalTuneMemoryPolicy.ReviewForRetention(trial,true,Now,PersonalTuneMemoryPolicy.MaximumProfiles).Status);
        foreach(var invalid in new[]{trial with { Effect=PersonalTuneEffect.WithinNoise },trial with { Effect=PersonalTuneEffect.Worse },
            trial with { AfterContext=Context(driver:'9') },trial with { SameOwnedTarget=false },trial with { IndependentCompleteBeforeAfter=false },
            trial with { ComparableQuality=false },trial with { SettingReadbackVerified=false },trial with { OriginalJournalled=false },
            trial with { VerifiedRestoreAvailable=false },trial with { ProtectedWorkloadPreserved=false },trial with { ConsentScopeMatches=false },
            trial with { RequiresReview=true },trial with { PendingReboot=true },trial with { AfterUtc=Now.AddMinutes(-20) }})
            Assert.Null(PersonalTuneMemoryPolicy.ReviewForRetention(invalid,true,Now,0).Entry);
        var accepted=PersonalTuneMemoryPolicy.ReviewForRetention(trial,true,Now,0);
        Assert.Equal(PersonalTuneRetention.ReadyForExplicitLocalSave,accepted.Status);
        Assert.True(PersonalTuneMemoryPolicy.ValidEntry(accepted.Entry));
    }

    [Fact]
    public void VersionedAuthenticatedBoundedCodecRejectsTamperWrongKeyAndUnrecognizedFields()
    {
        var entry=PersonalTuneMemoryPolicy.ReviewForRetention(Trial(),true,Now,0).Entry!;
        var bytes=PersonalTuneMemoryCodec.Serialize(entry,Key);
        Assert.InRange(bytes.Length,1,PersonalTuneMemoryCodec.MaximumRecordBytes);
        Assert.Equal(entry,PersonalTuneMemoryCodec.Read(bytes,Key));
        Assert.Null(PersonalTuneMemoryCodec.Read(bytes,new byte[32]));
        string json=Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain(Token('a'),json);Assert.DoesNotContain("process",json,StringComparison.OrdinalIgnoreCase);
        Assert.Null(PersonalTuneMemoryCodec.Read(Encoding.UTF8.GetBytes(json.Replace("GameMode","DisplayRefresh")),Key));
        Assert.Null(PersonalTuneMemoryCodec.Read(Encoding.UTF8.GetBytes(json[..^1]+",\"unrelated\":\"synthetic\"}"),Key));
        Assert.Null(PersonalTuneMemoryCodec.Read(Encoding.UTF8.GetBytes(json[..^1]+",\"schemaVersion\":1}"),Key));
        Assert.Null(PersonalTuneMemoryCodec.Read(new byte[PersonalTuneMemoryCodec.MaximumRecordBytes+1],Key));
    }

    [Fact]
    public void ExactMatchIsReviewOnlyDriftExpiryAndRevocationRequireNoAction()
    {
        var entry=PersonalTuneMemoryPolicy.ReviewForRetention(Trial(),true,Now,0).Entry!;
        var context=Context();
        Assert.Equal(PersonalTuneRecall.ReviewExactMatch,PersonalTuneMemoryPolicy.ReviewRecall(entry,context,null,true,Now));
        Assert.Equal(PersonalTuneRecall.OptInRequired,PersonalTuneMemoryPolicy.ReviewRecall(entry,context,null,false,Now));
        Assert.Equal(PersonalTuneRecall.ConditionsChanged,PersonalTuneMemoryPolicy.ReviewRecall(entry,Context(driver:'9'),null,true,Now));
        Assert.Equal(PersonalTuneRecall.Expired,PersonalTuneMemoryPolicy.ReviewRecall(entry,context,null,true,Now+PersonalTuneMemoryPolicy.Lifetime));
        var revoke=new PersonalTuneMemoryRevocation(1,entry.ProfileId,Now.AddMinutes(1));
        var bytes=PersonalTuneMemoryCodec.SerializeRevocation(revoke,Key);
        Assert.Equal(revoke,PersonalTuneMemoryCodec.ReadRevocation(bytes,Key));
        Assert.Null(PersonalTuneMemoryCodec.ReadRevocation(bytes,new byte[32]));
        Assert.Equal(PersonalTuneRecall.Revoked,PersonalTuneMemoryPolicy.ReviewRecall(entry,context,revoke,true,Now.AddMinutes(1)));
        Assert.Equal(PersonalTuneRecall.InvalidRecord,PersonalTuneMemoryPolicy.ReviewRecall(entry,context,revoke with { ProfileId=Guid.NewGuid() },true,Now.AddMinutes(1)));
    }
}
