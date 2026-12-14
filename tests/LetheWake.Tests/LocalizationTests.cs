using System.Globalization;
using LetheWake.Core.Localization;
using Xunit;

namespace LetheWake.Tests;

/// <summary>
/// Automated i18n parity gate: guarantees every message key exists in both zh-CN and en-US
/// and that language precedence (CLI -> config -> env -> OS culture) behaves deterministically.
/// </summary>
public sealed class LocalizationTests
{
    [Fact]
    public void RecoveryHintsRetainReceiptDetailsAndMachineCodes()
    {
        const string detail = "load_count_unverified: batch_1, expected=2";
        Assert.StartsWith("行数未核实", Messages.ExplainFailure(AppLanguage.ZhCn, detail));
        Assert.EndsWith(detail, Messages.ExplainFailure(AppLanguage.EnUs, detail));
        Assert.Equal("driver diagnostic", Messages.ExplainFailure(AppLanguage.ZhCn, "driver diagnostic"));
    }

    [Fact]
    public void Catalogs_ZhCnAndEnUs_HaveExactKeyParityAndNonEmptyValues()
    {
        var zh = Messages.GetCatalog(AppLanguage.ZhCn);
        var en = Messages.GetCatalog(AppLanguage.EnUs);

        var missingInZh = en.Keys.Except(zh.Keys).ToList();
        var missingInEn = zh.Keys.Except(en.Keys).ToList();

        Assert.Empty(missingInZh);
        Assert.Empty(missingInEn);

        foreach (var (key, value) in zh)
        {
            Assert.False(string.IsNullOrWhiteSpace(value), $"Empty zh-CN translation for key '{key}'.");
        }

        foreach (var (key, value) in en)
        {
            Assert.False(string.IsNullOrWhiteSpace(value), $"Empty en-US translation for key '{key}'.");
        }
    }

    [Fact]
    public void Resolve_RespectsPrecedence_CliThenConfigThenEnvThenOsCulture()
    {
        var zhCulture = CultureInfo.GetCultureInfo("zh-CN");
        var enCulture = CultureInfo.GetCultureInfo("en-US");

        Assert.Equal(AppLanguage.EnUs, Messages.Resolve("en-US", "zh-CN", "zh-CN", zhCulture));
        Assert.Equal(AppLanguage.ZhCn, Messages.Resolve(null, "zh-CN", "en-US", enCulture));
        Assert.Equal(AppLanguage.ZhCn, Messages.Resolve(null, null, "zh", enCulture));
        Assert.Equal(AppLanguage.ZhCn, Messages.Resolve(null, null, "", zhCulture));
        Assert.Equal(AppLanguage.EnUs, Messages.Resolve(null, null, "", enCulture));
    }

    [Fact]
    public void Format_RendersLocalizedSyncSummary()
    {
        var zh = Messages.Format(AppLanguage.ZhCn, "sync.ok", "mes_work_order", 100, 100, 2, 4096, "1.25");
        var en = Messages.Format(AppLanguage.EnUs, "sync.ok", "mes_work_order", 100, 100, 2, 4096, "1.25");

        Assert.Contains("读取=100", zh);
        Assert.Contains("read=100", en);
    }
}
