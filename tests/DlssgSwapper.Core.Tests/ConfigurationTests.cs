using DlssgSwapper.Core.Configuration;

namespace DlssgSwapper.Core.Tests;

public class IniFileTests
{
    private const string Sample = """
        ; Header comment
        [General]
        ; frame generation switch
        Enabled=1
        Capture=0

        [FrameGeneration]
        Optimized=1
        MaxGeneratedFrames=5

        [Logging]
        Level=1
        """;

    [Fact]
    public void Set_ChangesOnlyTargetKeyAndPreservesCommentsAndOrder()
    {
        var ini = IniFile.Parse(Sample);
        ini.Set("General", "Enabled", "0");
        ini.Set("Logging", "Level", "2");

        string rendered = ini.Render();
        Assert.Contains("; frame generation switch", rendered);
        Assert.Contains("Enabled=0", rendered);
        Assert.Contains("Level=2", rendered);
        Assert.Contains("Capture=0", rendered); // untouched
        Assert.True(rendered.IndexOf("Enabled=0") < rendered.IndexOf("[FrameGeneration]"));
    }

    [Fact]
    public void Set_CreatesKeyInsideExistingSection_NotDuplicateSection()
    {
        var ini = IniFile.Parse("[A]\nx=1\n[B]\ny=2\n");
        ini.Set("A", "z", "3");

        string rendered = ini.Render();
        int a = rendered.IndexOf("[A]");
        int b = rendered.IndexOf("[B]");
        Assert.InRange(rendered.IndexOf("z=3"), a, b);
        Assert.Equal(rendered.IndexOf("[A]"), rendered.LastIndexOf("[A]"));
    }

    [Fact]
    public void Set_CreatesMissingSectionAtEnd()
    {
        var ini = IniFile.Parse("[A]\nx=1\n");
        ini.Set("Logging", "Level", "1");

        string rendered = ini.Render();
        Assert.Contains("[Logging]", rendered);
        Assert.True(rendered.IndexOf("[Logging]") > rendered.IndexOf("[A]"));
    }

    [Fact]
    public void Render_IsIdempotent()
    {
        var ini = IniFile.Parse(Sample);
        ini.Set("Logging", "Directory", "custom");
        string once = ini.Render();
        var again = IniFile.Parse(once);
        Assert.Equal(once, again.Render());
    }

    [Fact]
    public void Get_ReturnsValue_IgnoringCase()
    {
        var ini = IniFile.Parse(Sample);
        Assert.Equal("1", ini.Get("general", "enabled"));
        Assert.Null(ini.Get("Logging", "Missing"));
    }
}

public class IniApplierTests
{
    private static string Template() =>
        Path.Combine(AppContext.BaseDirectory, "payloads", "templates", "sm86-default.ini");

    [Fact]
    public void Apply_WritesEveryManagedKey()
    {
        var ini = IniFile.Load(Template());
        IniApplier.Apply(ini, new FrameGenSettings
        {
            Enabled = 0,
            Optimized = 0,
            Preset = FrameGenPreset.C,
            Engine = FrameGenEngine.XeSS,
            MaxGeneratedFrames = 2,
            DlssMode = DlssAccelerationMode.Performance,
            XeSSMode = XeSSAccelerationMode.Performance,
            SuperResolutionMode = SuperResolutionMode.AutoPerf,
            RayReconstructionMode = RayReconstructionMode.Mixed,
            LoggingLevel = 0,
        });

        string rendered = ini.Render();
        Assert.Contains("Enabled=0", rendered);
        Assert.Contains("MaxGeneratedFrames=2", rendered);
        Assert.Contains("Level=0", rendered);

        // 0.4.0 moved the DLSS-only keys into [DLSSG]; 0.4.1 and 0.4.3 keep them there.
        Assert.Equal("0", ini.Get("DLSSG", "Optimized"));
        Assert.Equal("Performance", ini.Get("DLSSG", "Mode"));
        Assert.Equal("C", ini.Get("DLSSG", "Preset"));
        Assert.Equal("XeSS", ini.Get("FrameGeneration", "Engine"));
        Assert.Equal("Performance", ini.Get("XeSSFG", "Mode"));
        Assert.Equal("Auto-PERF", ini.Get("SuperResolution", "Mode"));
        Assert.Equal("Mixed", ini.Get("RayReconstruction", "Mode"));
        Assert.Null(ini.Get("FrameGeneration", "Optimized"));
    }

    [Fact]
    public void Apply_LeavesUnmanagedKeysAtTemplateDefaults()
    {
        var ini = IniFile.Load(Template());
        IniApplier.Apply(ini, FrameGenSettings.Defaults());

        string rendered = ini.Render();
        Assert.Contains("Mode=Bundled", rendered);
        Assert.Contains("Directory=dlssg_sm86\\logs", rendered);
        Assert.Equal("Middle", ini.Get("XeSSFG", "FlowResolution"));
        // 0.4.1 turned UseHudless into a tri-state key with Auto as the factory value; 0.4.2 made
        // Auto mean the same as 0.
        Assert.Equal("Auto", ini.Get("XeSSFG", "UseHudless"));
        // 0.4.3 added the per-engine kernel mode and the RR section.
        Assert.Equal("Quality", ini.Get("DLSSG", "Mode"));
        Assert.Equal("Quality", ini.Get("XeSSFG", "Mode"));
        Assert.Equal("Off", ini.Get("RayReconstruction", "Mode"));
        // The super-resolution section ships in the factory file from 0.4.0 on.
        Assert.Equal("Off", ini.Get("SuperResolution", "Mode"));
    }

    [Theory]
    [InlineData(6)]
    [InlineData(16)]
    public void OutOfRange_MaxGeneratedFrames_Throws(int value)
    {
        var ini = IniFile.Load(Template());
        var settings = FrameGenSettings.Defaults() with { MaxGeneratedFrames = value };

        var ex = Assert.Throws<ArgumentException>(() => IniApplier.Apply(ini, settings));
        Assert.Contains("MaxGeneratedFrames", ex.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void OptimizedTier_AcceptsZeroToThree(int tier)
    {
        var ini = IniFile.Load(Template());
        IniApplier.Apply(ini, FrameGenSettings.Defaults() with { Optimized = tier });

        Assert.Equal(tier.ToString(), ini.Get("DLSSG", "Optimized"));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    public void OptimizedTier_OutOfRange_Throws(int tier)
    {
        var ini = IniFile.Load(Template());
        var settings = FrameGenSettings.Defaults() with { Optimized = tier };

        var ex = Assert.Throws<ArgumentException>(() => IniApplier.Apply(ini, settings));
        Assert.Contains("Optimized", ex.Message);
    }

    [Theory]
    [InlineData(FrameGenPreset.A, "A")]
    [InlineData(FrameGenPreset.B, "B")]
    [InlineData(FrameGenPreset.C, "C")]
    public void Preset_IsWrittenToTheDlssgSection(FrameGenPreset preset, string expected)
    {
        var ini = IniFile.Load(Template());
        IniApplier.Apply(ini, FrameGenSettings.Defaults() with { Preset = preset });

        Assert.Equal(expected, ini.Get("DLSSG", "Preset"));
    }

    [Fact]
    public void Defaults_MatchTheFactoryIni()
    {
        var settings = FrameGenSettings.Defaults();
        Assert.Equal(1, settings.Enabled);
        Assert.Equal(1, settings.Optimized); // 0.4.1 factory default
        Assert.Equal(FrameGenPreset.A, settings.Preset);
        Assert.Equal(FrameGenEngine.Dlss, settings.Engine);
        Assert.Equal(3, settings.MaxGeneratedFrames);
        Assert.Equal(DlssAccelerationMode.Quality, settings.DlssMode);
        Assert.Equal(XeSSAccelerationMode.Quality, settings.XeSSMode);
        Assert.Equal(SuperResolutionMode.Off, settings.SuperResolutionMode);
        Assert.Equal(RayReconstructionMode.Off, settings.RayReconstructionMode);
        Assert.Equal(1, settings.LoggingLevel);
    }

    [Fact]
    public void FactoryTemplateDefaults_MatchTheApplierDefaults()
    {
        var template = IniFile.Load(Template());

        Assert.Equal("1", template.Get("General", "Enabled"));
        Assert.Equal("DLSS", template.Get("FrameGeneration", "Engine"));
        Assert.Equal("1", template.Get("DLSSG", "Optimized"));
        Assert.Equal("Quality", template.Get("DLSSG", "Mode"));
        Assert.Equal("A", template.Get("DLSSG", "Preset"));
        Assert.Equal("Quality", template.Get("XeSSFG", "Mode"));
        Assert.Equal("3", template.Get("FrameGeneration", "MaxGeneratedFrames"));
        Assert.Equal("Off", template.Get("SuperResolution", "Mode"));
        Assert.Equal("Off", template.Get("RayReconstruction", "Mode"));
        Assert.Equal("1", template.Get("Logging", "Level"));
    }

    [Theory]
    [InlineData(DlssAccelerationMode.Quality, "Quality")]
    [InlineData(DlssAccelerationMode.Performance, "Performance")]
    public void DlssMode_IsWrittenToTheDlssgSection(DlssAccelerationMode mode, string expected)
    {
        var ini = IniFile.Load(Template());
        IniApplier.Apply(ini, FrameGenSettings.Defaults() with { DlssMode = mode });

        Assert.Equal(expected, ini.Get("DLSSG", "Mode"));
    }

    [Theory]
    [InlineData(XeSSAccelerationMode.Quality, "Quality")]
    [InlineData(XeSSAccelerationMode.Performance, "Performance")]
    public void XeSSMode_IsWrittenToTheXeSSSection(XeSSAccelerationMode mode, string expected)
    {
        var ini = IniFile.Load(Template());
        IniApplier.Apply(ini, FrameGenSettings.Defaults() with { XeSSMode = mode });

        Assert.Equal(expected, ini.Get("XeSSFG", "Mode"));
    }

    [Theory]
    [InlineData(SuperResolutionMode.Off, "Off")]
    [InlineData(SuperResolutionMode.AutoPerf, "Auto-PERF")]
    [InlineData(SuperResolutionMode.AutoInt8, "Auto-INT8")]
    [InlineData(SuperResolutionMode.MPerf, "M-PERF")]
    [InlineData(SuperResolutionMode.LPerf, "L-PERF")]
    [InlineData(SuperResolutionMode.MInt8, "M-INT8")]
    [InlineData(SuperResolutionMode.LInt8, "L-INT8")]
    [InlineData(SuperResolutionMode.MFp16, "M-FP16")]
    [InlineData(SuperResolutionMode.LFp16, "L-FP16")]
    public void SuperResolutionMode_UsesTheModSpelling(SuperResolutionMode mode, string expected)
    {
        var ini = IniFile.Load(Template());
        IniApplier.Apply(ini, FrameGenSettings.Defaults() with { SuperResolutionMode = mode });

        Assert.Equal(expected, ini.Get("SuperResolution", "Mode"));
    }

    [Theory]
    [InlineData(RayReconstructionMode.Off, "Off")]
    [InlineData(RayReconstructionMode.Mixed, "Mixed")]
    [InlineData(RayReconstructionMode.Performance, "Performance")]
    public void RayReconstructionMode_IsWrittenToItsSection(RayReconstructionMode mode, string expected)
    {
        var ini = IniFile.Load(Template());
        IniApplier.Apply(ini, FrameGenSettings.Defaults() with { RayReconstructionMode = mode });

        Assert.Equal(expected, ini.Get("RayReconstruction", "Mode"));
    }

    // The tool only writes what 0.4.3 still reads: a removed value would make the mod refuse the
    // feature it belongs to (configuration_invalid), not fall back to a default.
    [Fact]
    public void Applier_NeverWritesAValueTheModRejects()
    {
        var ini = IniFile.Load(Template());
        IniApplier.Apply(ini, FrameGenSettings.Defaults());

        Assert.DoesNotContain("Auto", ini.Get("DLSSG", "Preset"));
        Assert.DoesNotContain("On", ini.Get("SuperResolution", "Mode"));
        Assert.Equal("Off", ini.Get("RayReconstruction", "Mode"));
    }
}
