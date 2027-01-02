using System;
using System.Linq;
using System.Text.Json;
using Opti.Workflow.Monitoring;

internal static class PassiveGraphicsHeadroomFixture
{
    private static int checks;
    private static void Check(bool value,string label){++checks;if(!value)throw new Exception(label);}
    public static void RunAll()
    {
        checks=0;
        object owner=new(),adapter=new(),target=new(),obs=new(),workload=new(),remote=new();
        using var scope=new PassiveGraphicsScope(owner,adapter,target,obs,workload,remote);
        var before=new PassiveGraphicsWindow(scope,adapter,target,obs,workload,remote,0,60000,1000,60,
            Enumerable.Repeat<double?>(95,60).ToArray(),8400,140,14,24,0,3600,0,18,0,0,
            true,true,144,true,false,true,true,true,false,false,20,true);
        PassiveGraphicsRecommendation Recommend(PassiveGraphicsWindow w,int floor=100)=>PassiveGraphicsHeadroom.Recommend(owner,scope,w,floor);
        var recommended=Recommend(before);
        Check(recommended.Decision==PassiveGraphicsDecision.RenderContentionCandidate&&recommended.SuggestedLimitFps==125,
            "actual bounded cap candidate");
        Check(recommended.ObservedRenderSkipsPerMinute==18&&recommended.SaturatedSlotPercent==100&&
            !recommended.CanApplyAutomatically&&!recommended.CanClaimCause&&!recommended.CanClaimFpsIncrease,"no authority");
        Check(Recommend(before,130).Decision==PassiveGraphicsDecision.KeepCurrentLimit,"user floor");
        Check(Recommend(before with{KnownLimiterAvailable=false}).SuggestedLimitFps is null,"no limiter capability");
        Check(Recommend(before with{KnownGameLimitFps=null}).SuggestedLimitFps is null,"unknown explicit cap");
        Check(Recommend(before with{KnownGameLimitFps=null,KnownGameExplicitlyUnlimited=true}).SuggestedLimitFps==125,
            "verified unlimited setting");
        Check(Recommend(before with{KnownGameExplicitlyUnlimited=true}).SuggestedLimitFps is null,"contradictory cap");
        Check(Recommend(before with{KnownGameLimitFps=60}).SuggestedLimitFps is null,"inconsistent explicit cap");
        Check(Recommend(before with{ObsRenderSkippedEnd=0}).Decision==PassiveGraphicsDecision.NoSustainedRenderContention,"no losses");
        Check(Recommend(before with{ObsOutputSkippedEnd=12}).Decision==PassiveGraphicsDecision.OtherBottleneckNeedsReview,"output thread not render");
        Check(Recommend(before with{ExplicitTargetBudgetPressure=true}).Decision==PassiveGraphicsDecision.OtherBottleneckNeedsReview,"VRAM not saturation");
        Check(Recommend(before with{DriverOrThermalFault=true}).Decision==PassiveGraphicsDecision.OtherBottleneckNeedsReview,"thermal or driver fault");
        Check(Recommend(before with{RenderEnginePercent=Enumerable.Repeat<double?>(60,60).ToArray()}).Decision==
            PassiveGraphicsDecision.NoSustainedRenderContention,"low GPU load");
        Check(Recommend(before with{RenderEnginePercent=Enumerable.Repeat<double?>(95,53).Concat(Enumerable.Repeat<double?>(null,7)).ToArray()}).Decision==
            PassiveGraphicsDecision.Unconfirmed,"missing coverage");
        Check(Recommend(before with{RenderEnginePercent=Enumerable.Repeat<double?>(95,48).Concat(Enumerable.Repeat<double?>(0,12)).ToArray()}).Decision==
            PassiveGraphicsDecision.RenderContentionCandidate,"80% sustained exact");
        foreach(var malformed in new[]{
            before with{ExpectedSlots=61},before with{QualifiedTargetFrames=false},before with{QualifiedSameAdapterEngine=false},
            before with{QualifiedLocalObsStats=false},before with{ObsOutputActive=false},before with{ExactSameOutput=false},
            before with{Adapter=new object()},before with{Target=new object()},before with{Obs=new object()},before with{Remote=new object()},
            before with{Workload=new object()},before with{FrameCount=0},before with{FrameCount=500},
            before with{FrameP99Ms=1},before with{DisplayedFps=double.NaN},
            before with{ObsRenderSkippedStart=20},before with{ObsRenderedEnd=0},before with{ObsOutputSkippedStart=2},
            before with{EndTick=1000000},before with{Frequency=0},
            before with{RenderEnginePercent=Enumerable.Repeat<double?>(double.NaN,60).ToArray()}})
            Check(Recommend(malformed).Decision==PassiveGraphicsDecision.Unconfirmed,"malformed evidence");
        Check(PassiveGraphicsHeadroom.Recommend(new object(),scope,before,100).Decision==PassiveGraphicsDecision.Unconfirmed,"foreign owner");
        var after=before with{StartTick=61000,EndTick=121000,FrameCount=7440,DisplayedFps=124,
            FrameP95Ms=13,FrameP99Ms=18,ObsRenderedStart=3600,ObsRenderedEnd=7200,
            ObsRenderSkippedStart=18,ObsRenderSkippedEnd=22,
            RenderEnginePercent=Enumerable.Repeat<double?>(82,60).ToArray(),KnownGameLimitFps=125,
            ProtectedRemoteP95Ms=21};
        PassiveGraphicsRecheck Verify(PassiveGraphicsWindow w)=>PassiveGraphicsHeadroom.Verify(owner,scope,before,w,100,125);
        var verified=Verify(after);
        Check(verified.Result==PassiveGraphicsResult.CandidateBenefitObserved&&!verified.CanKeepAutomatically&&
            !verified.CanRollbackAutomatically&&!verified.CanClaimFpsIncrease,"comparative benefit but no automatic authority");
        Check(Verify(after with{ProtectedRemoteP95Ms=25}).Result==PassiveGraphicsResult.ProtectedQualityRegressed,"remote quality");
        Check(Verify(after with{ObsOutputSkippedEnd=4}).Result==PassiveGraphicsResult.ProtectedQualityRegressed,"output quality");
        Check(Verify(after with{FrameP99Ms=30}).Result==PassiveGraphicsResult.ProtectedQualityRegressed,"tail quality");
        Check(Verify(after with{DisplayedFps=95,FrameCount=5700}).Result==PassiveGraphicsResult.ProtectedQualityRegressed,"user FPS floor");
        Check(Verify(after with{FrameP99Ms=23}).Result==PassiveGraphicsResult.NoComparableBenefit,"tail improvement inadequate");
        Check(Verify(after with{ObsRenderSkippedEnd=35}).Result==PassiveGraphicsResult.NoComparableBenefit,"render improvement inadequate");
        Check(Verify(after with{RenderEnginePercent=before.RenderEnginePercent}).Result==PassiveGraphicsResult.NoComparableBenefit,"unchanged saturation");
        Check(Verify(after with{QualifiedRemoteQuality=false}).Result==PassiveGraphicsResult.Unconfirmed,"unknown remote quality");
        Check(Verify(after with{StartTick=10000,EndTick=70000}).Result==PassiveGraphicsResult.Unconfirmed,"overlapping windows");
        Check(Verify(after with{StartTick=361000,EndTick=421000}).Result==PassiveGraphicsResult.Unconfirmed,"stale workload");
        Check(Verify(after with{KnownGameLimitFps=124}).Result==PassiveGraphicsResult.Unconfirmed,"wrong cap readback");
        Check(Verify(after with{Target=new object()}).Result==PassiveGraphicsResult.Unconfirmed,"target drift");
        Check(Verify(after with{ObsOutputActive=false}).Result==PassiveGraphicsResult.Unconfirmed,"output stopped");
        Check(JsonSerializer.Serialize(before)=="{}","private input serialization");
        var json=JsonSerializer.Serialize(recommended);
        Check(!json.Contains("Owner",StringComparison.OrdinalIgnoreCase)&&!json.Contains("Adapter",StringComparison.OrdinalIgnoreCase)&&
            !json.Contains("Target",StringComparison.OrdinalIgnoreCase)&&!json.Contains("Remote",StringComparison.OrdinalIgnoreCase),
            "detached output identifiers absent");
        scope.Dispose();Check(Recommend(before).Decision==PassiveGraphicsDecision.Unconfirmed,"retired scope");
        Console.WriteLine($"PASSIVE_GRAPHICS_HEADROOM_PORTABLE_CHECKS={checks}");
    }
}
