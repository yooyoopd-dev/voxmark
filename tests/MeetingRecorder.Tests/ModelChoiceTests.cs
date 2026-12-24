using MeetingRecorder.Services;
using Xunit;
using static MeetingRecorder.Services.ModelChoice;

namespace MeetingRecorder.Tests;

public class ModelChoiceTests
{
    private static ModelFile File(string name, long size = 100) => new("/m/" + name, name, size, default);

    private static readonly ModelFile Small = File("ggml-small-q8_0.bin", 250), SmallEn = File("ggml-small.en.bin", 470),
        Turbo = File("ggml-large-v3-turbo-q8_0.bin", 870), Medium = File("ggml-medium-q5_0.bin", 540),
        Distil = File("ggml-distil-large-v3.5.bin", 1500), Base = File("ggml-base.bin", 140);

    private static readonly ModelFile[] All = { Small, SmallEn, Turbo, Medium, Distil, Base };

    private static SpeedProfile Profile(params (ModelFile Model, string Engine, double? Full, double? Short)[] rows)
    {
        var profile = new SpeedProfile();
        foreach (var r in rows)
        {
            var e = profile.FindOrAdd(r.Model, r.Engine);
            e.FullRtf = r.Full;
            e.ShortRtf = r.Short;
        }
        return profile;
    }

    [Fact]
    public void RankingFollowsTheMeasurements()
    {
        string[] korean = { "ggml-large-v3-turbo-q5_0.bin", "ggml-large-v3-q5_0.bin", "ggml-medium.bin", "ggml-small.bin", "ggml-base.bin", "ggml-tiny.bin" };
        Assert.Equal(korean, korean.OrderByDescending(n => Rank(n, false)));
        Assert.True(Rank(Distil.Name, true) > Rank(Turbo.Name, true));
        Assert.Equal(0, Rank(Distil.Name, false));
        Assert.Equal(0, Rank(SmallEn.Name, false));
        Assert.Equal(0, Rank("my-own-model.bin", true));
    }

    [Fact]
    public void LiveTakesTheBestModelThatKeepsUp()
    {
        // The numbers of the test server: turbo and medium fall behind.
        var slow = Profile((Small, "CPU", null, .26), (Turbo, "CPU", null, 1.31), (Medium, "CPU", null, .99));
        Assert.Equal(Small, PickLive(All, slow, "CPU", "ko"));

        var fast = Profile((Small, "CPU", null, .1), (Turbo, "CPU", null, .5), (Medium, "CPU", null, .4));
        Assert.Equal(Turbo, PickLive(All, fast, "CPU", "ko"));
    }

    [Fact]
    public void AnEnglishOnlyModelIsOnlyForEnglish()
    {
        var profile = Profile((Distil, "CPU", .2, .1), (Small, "CPU", .2, .1));
        Assert.Equal(Distil, PickLive(All, profile, "CPU", "en"));
        Assert.Equal(Small, PickLive(All, profile, "CPU", "ko"));
        Assert.Equal(Small, PickLive(All, profile, "CPU", "auto"));
        Assert.Null(PickLive(new[] { Distil }, profile, "CPU", "ko"));
    }

    [Fact]
    public void UnmeasuredCpuStartsSmallAndGpuStartsBest()
    {
        var none = new SpeedProfile();
        Assert.Equal(Small, PickLive(All, none, "CPU", "ko"));
        Assert.Equal(SmallEn, PickLive(All, none, "CPU", "en"));
        Assert.Equal(Turbo, PickLive(All, none, "CUDA", "ko"));
        Assert.Equal(Medium, PickLive(new[] { Turbo, Medium }, none, "CPU", "ko"));
    }

    [Fact]
    public void AMeetingDuringTheSpeedTestDoesNotGetAWorseModel() =>
        Assert.Equal(Small, PickLive(All, Profile((Base, "CPU", null, .1)), "CPU", "ko"));

    [Fact]
    public void WhenNothingKeepsUpTheFastestRuns() =>
        Assert.Equal(Medium, PickLive(new[] { Turbo, Medium },
            Profile((Turbo, "CPU", null, 2.5), (Medium, "CPU", null, 1.8)), "CPU", "ko"));

    [Fact]
    public void AFailedModelIsNeverPicked()
    {
        var profile = Profile((Turbo, "Vulkan", .1, null), (Small, "Vulkan", .05, null));
        profile.Find(Turbo, "Vulkan")!.Failed = "wrong text";
        Assert.Equal(Small, PickLive(new[] { Turbo, Small }, profile, "Vulkan", "ko"));
        Assert.Null(PickFinal(new[] { Turbo, Small }, profile, "Vulkan", "ko", Small.Name));
    }

    [Fact]
    public void FinalPassTakesTheBestFileOnlyWhenItBeatsTheLiveOne()
    {
        var none = new SpeedProfile();
        Assert.Equal(Turbo, PickFinal(All, none, "CPU", "ko", Small.Name));
        Assert.Equal(Distil, PickFinal(All, none, "CPU", "en", SmallEn.Name));
        Assert.Null(PickFinal(All, none, "CPU", "ko", Turbo.Name));
        Assert.Null(PickFinal(All, none, "CPU", "ko", "my-own-model.bin"));
    }

    [Theory]
    [InlineData(.3, .9, true)]    // integrated graphics slower than the CPU
    [InlineData(.9, .3, false)]
    [InlineData(.3, .2, false)]
    public void TheFasterEngineRunsOneNamedModel(double cpu, double vulkan, bool cpuWins) =>
        Assert.Equal(cpuWins, CpuBeatsVulkan(new[] { Turbo },
            Profile((Turbo, "CPU", null, cpu), (Turbo, "Vulkan", vulkan, null)), "ko"));

    [Fact]
    public void ABetterModelBeatsAFasterEngine()
    {
        // The CPU is quicker with small, but only Vulkan keeps up with turbo.
        var profile = Profile((Small, "CPU", null, .2), (Turbo, "CPU", null, 1.3),
                              (Small, "Vulkan", .3, null), (Turbo, "Vulkan", .6, null));
        Assert.False(CpuBeatsVulkan(new[] { Small, Turbo }, profile, "ko"));
    }

    [Fact]
    public void VulkanStaysUntilBothEnginesAreMeasured()
    {
        Assert.False(CpuBeatsVulkan(All, new SpeedProfile(), "ko"));
        Assert.False(CpuBeatsVulkan(All, Profile((Small, "CPU", null, .2)), "ko"));
        var broken = Profile((Small, "CPU", null, .2), (Small, "Vulkan", null, null));
        broken.Find(Small, "Vulkan")!.Failed = "crashed";
        Assert.True(CpuBeatsVulkan(All, broken, "ko"));
    }

    [Fact]
    public void TheShortWindowIsUsedWhenTheFullOneIsTooSlow()
    {
        var both = Profile((Turbo, "CPU", .5, .25), (Medium, "CPU", .9, .5), (Distil, "CPU", null, 1.2));
        Assert.False(UseShortWindow(both.Find(Turbo, "CPU"), Turbo.Name, "en"));
        Assert.True(UseShortWindow(both.Find(Medium, "CPU"), Medium.Name, "en"));
        Assert.True(UseShortWindow(both.Find(Distil, "CPU"), Distil.Name, "en"));
        Assert.True(UseShortWindow(both.Find(Turbo, "CPU"), Turbo.Name, "ko"));
        Assert.False(UseShortWindow(null, Turbo.Name, "en"));
        Assert.Equal(.5, LiveRtf(both.Find(Medium, "CPU"), Medium.Name, "en"));
    }

    [Theory]
    [InlineData(.65, 0)]
    [InlineData(1.0, 0)]
    [InlineData(2.56, 34.6)]
    public void LostTextMatchesTheQueueRule(double rtf, double minutes) =>
        Assert.Equal(minutes, LostMinutesPerHour(rtf), 1);

    [Fact]
    public void AReplacedFileIsMeasuredAgain()
    {
        var profile = Profile((Turbo, "CPU", null, 1));
        var replaced = Turbo with { Size = 1 };
        Assert.Null(profile.Find(replaced, "CPU"));
        profile.FindOrAdd(replaced, "CPU");
        Assert.Single(profile.Entries);
    }
}
