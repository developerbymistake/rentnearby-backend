using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Face;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Infrastructure.Services.FaceAdmin;

namespace RentNearBy.Tests.FaceAdmin;

public class FaceAdminRulesTests
{
    [Fact]
    public void Only_the_four_listed_chips_are_a_reject_reason()
    {
        Assert.Equal("Poor quality", FaceAdminRules.Chip(" Poor quality "));
        Assert.Equal(4, FaceAdminRules.RejectChips.Count);
        Assert.Null(FaceAdminRules.Chip("poor quality"));
        Assert.Null(FaceAdminRules.Chip(""));
        Assert.Null(FaceAdminRules.Chip(null));
        Assert.Null(FaceAdminRules.Chip("You look different from your photos"));
    }

    [Fact]
    public void A_note_is_trimmed_blank_means_none_and_a_long_one_is_refused_not_cut()
    {
        Assert.Null(FaceAdminRules.Note("   "));
        Assert.Equal("x", FaceAdminRules.Note(" x "));
        Assert.False(FaceAdminRules.NoteTooLong(new string('a', FaceAdminRules.NoteMax)));
        Assert.True(FaceAdminRules.NoteTooLong(new string('a', FaceAdminRules.NoteMax + 1)));
    }

    [Fact]
    public void Status_defaults_to_pending_and_unknown_is_refused()
    {
        Assert.Equal("pending", FaceAdminRules.Status(null));
        Assert.Equal("pending", FaceAdminRules.Status("Pending"));
        Assert.Equal("done", FaceAdminRules.Status(" DONE "));
        Assert.Null(FaceAdminRules.Status("all"));
    }

    [Fact]
    public void Page_size_is_clamped()
    {
        Assert.Equal(20, FaceAdminRules.PageOf(0, 20));
        Assert.Equal(FaceAdminRules.PageSizeMax, FaceAdminRules.PageOf(9999, 20));
        Assert.Equal(1, FaceAdminRules.PageOf(-5, 0));
    }

    [Fact]
    public void Flags_show_duplicate_mock_low_score_and_many_accounts()
    {
        var o = new FaceAdminOptions { LowScoreBelow = 0.5f, ManyAccountsPerDevice = 3 };
        Assert.Empty(FaceAdminRules.Flags(false, false, 0.9f, 1, o));
        Assert.Equal(["duplicate", "mockLocation", "lowScore", "manyAccounts"], FaceAdminRules.Flags(true, true, 0.4f, 3, o));
        Assert.Empty(FaceAdminRules.Flags(false, null, null, 0, o));
    }

    [Fact]
    public void Reset_means_a_record_exists_while_the_user_is_not_verified()
    {
        Assert.True(FaceAdminRules.IsReset(true, FaceStatuses.None));
        Assert.False(FaceAdminRules.IsReset(true, FaceStatuses.Verified));
        Assert.False(FaceAdminRules.IsReset(false, FaceStatuses.None));
    }

    [Fact]
    public void Only_a_person_report_is_upheld()
    {
        Assert.True(FaceAdminRules.ReportUpholds(ReportScopes.User));
        Assert.False(FaceAdminRules.ReportUpholds("Stay"));
    }

    [Fact]
    public void An_embedder_name_is_trusted_only_for_a_check_of_the_same_model_set()
    {
        Assert.True(FaceAdminRules.SameModelSet("v1:abc", "v1:abc"));
        Assert.False(FaceAdminRules.SameModelSet("v1:abc", "v2:abc"));
    }

    [Fact]
    public void The_fake_model_set_gives_names_without_any_file()
    {
        var resolver = new FaceEmbeddingModelResolver(Microsoft.Extensions.Options.Options.Create(new RentNearBy.Infrastructure.Services.FaceModels.FaceModelOptions { UseFake = true }));
        var names = resolver.Current();
        Assert.NotNull(names);
        Assert.StartsWith("fake", names!.EmbeddingModel);
    }

    [Fact]
    public void Without_a_manifest_the_names_are_unknown_never_guessed()
    {
        var dir = Path.Combine(Path.GetTempPath(), "face-admin-nomanifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var resolver = new FaceEmbeddingModelResolver(Microsoft.Extensions.Options.Options.Create(new RentNearBy.Infrastructure.Services.FaceModels.FaceModelOptions { Dir = dir }));
            Assert.Null(resolver.Current());
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void A_manifest_gives_the_same_names_the_worker_writes()
    {
        var dir = Path.Combine(Path.GetTempPath(), "face-admin-manifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var h = new string('a', 64);
            var json = $$"""{"version":"t1","models":[{"role":"detector","name":"d","version":"1","file":"d.onnx","sha256":"{{h}}","inputSize":64},{"role":"embedder","name":"sface","version":"2","file":"e.onnx","sha256":"{{h}}","inputSize":112},{"role":"spoof","name":"s","version":"3","file":"s.onnx","sha256":"{{h}}","inputSize":80,"scale":2.7}]}""";
            File.WriteAllText(Path.Combine(dir, "models.json"), json);
            var manifest = FaceModelManifest.Parse(json);
            var names = new FaceEmbeddingModelResolver(Microsoft.Extensions.Options.Options.Create(new RentNearBy.Infrastructure.Services.FaceModels.FaceModelOptions { Dir = dir })).Current();
            Assert.Equal(manifest.ModelVersion(), names!.ModelVersion);
            Assert.Equal(manifest.EmbeddingModel(), names.EmbeddingModel);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
