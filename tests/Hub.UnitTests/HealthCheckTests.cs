using System.Text.Json.Nodes;
using Hub.Modules.Channels;
using Hub.Modules.Channels.Application.Marketing;
using Hub.Modules.Channels.Publishers;

namespace Hub.UnitTests;

public class HealthCheckTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 14, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Une_connexion_expiree_est_signalee_avec_quoi_faire()
    {
        var issues = HealthCheck.Evaluate(
            [
                new(ChannelType.Facebook, true, null, 1, Now.AddHours(-3)),
                new(ChannelType.GoogleBusiness, false, "Le jeton Google n'est plus valide : reconnectez Google Business dans Canaux (invalid_grant).", 1, Now.AddHours(-3)),
            ], "3 publication(s) préparée(s).", true, Now.AddHours(-3), Now);
        var issue = Assert.Single(issues);
        Assert.Equal("connexion:GoogleBusiness", issue.Key);
        Assert.Contains("Google Business ne publie plus", issue.Message);
    }

    [Fact]
    public void La_limite_d_appels_n_est_signalee_que_si_elle_dure()
    {
        var once = new ChannelLastSend(ChannelType.Instagram, false, InstagramPublisher.RateLimited, 1, Now);
        Assert.Empty(HealthCheck.Evaluate([once], null, true, Now, Now));
        var issues = HealthCheck.Evaluate([once with { Attempts = 4 }], null, true, Now, Now);
        Assert.Equal("limite:Instagram", Assert.Single(issues).Key);
    }

    [Fact]
    public void Une_cle_IA_refusee_est_expliquee()
    {
        var summary = "6 publication(s) préparée(s). Problèmes : IA indisponible, textes de secours utilisés : L'IA n'a pas pu répondre (code 401).";
        var issue = Assert.Single(HealthCheck.Evaluate([], summary, true, Now, Now));
        Assert.Equal("ia", issue.Key);
        Assert.Contains("Anthropic__ApiKey", issue.Message);
        Assert.Contains("refusée", issue.Message);
    }

    [Fact]
    public void Plus_rien_ne_part_depuis_deux_jours_alors_que_le_pilote_tourne()
    {
        var issue = Assert.Single(HealthCheck.Evaluate([], null, true, Now.AddDays(-16), Now));
        Assert.Equal("silence", issue.Key);
        Assert.Contains("16 jours", issue.Message);
        Assert.Empty(HealthCheck.Evaluate([], null, autopilotOn: false, Now.AddDays(-16), Now));
        Assert.Empty(HealthCheck.Evaluate([], null, true, Now.AddHours(-20), Now));
    }

    [Fact]
    public void Tout_va_bien_aucun_probleme()
    {
        Assert.Empty(HealthCheck.Evaluate(
            [new(ChannelType.Facebook, true, null, 1, Now), new(ChannelType.Instagram, true, null, 1, Now)],
            "7 publication(s) préparée(s).", true, Now.AddHours(-5), Now));
    }

    [Fact]
    public void Le_bilan_apparait_sur_le_voyant_du_calendrier()
    {
        var google = MarketingHealth.FromSystem(new SystemIssue("connexion:GoogleBusiness", "Google Business ne publie plus."));
        Assert.Equal((HealthLevel.Error, HealthAction.OpenChannels), (google.Level, google.Action));
        Assert.Equal(HealthAction.Retry, MarketingHealth.FromSystem(new SystemIssue("ia", "x")).Action);
        Assert.Equal(HealthLevel.Warning, MarketingHealth.FromSystem(new SystemIssue("silence", "x")).Level);
    }

    [Theory]
    [InlineData("4")]
    [InlineData("17")]
    [InlineData("32")]
    [InlineData("613")]
    public void Instagram_reconnait_la_limite_d_appels(string code)
    {
        var error = InstagramPublisher.ErrorOf(JsonNode.Parse("{\"error\":{\"code\":" + code + ",\"message\":\"Application request limit reached\"}}"));
        Assert.Equal(InstagramPublisher.RateLimited, error);
        Assert.True(RetryPolicy.IsRateLimited(error));
        Assert.False(RetryPolicy.IsPermanent(error));
    }

    [Fact]
    public void La_limite_d_appels_attend_une_heure_et_insiste_plus_longtemps()
    {
        var error = InstagramPublisher.RateLimited;
        Assert.False(RetryPolicy.ShouldRetry(1, Now.AddMinutes(-40), error, Now));
        Assert.True(RetryPolicy.ShouldRetry(1, Now.AddMinutes(-61), error, Now));
        Assert.True(RetryPolicy.ShouldRetry(5, Now.AddHours(-2), error, Now));
        Assert.False(RetryPolicy.IsStuck(5, error));
        Assert.True(RetryPolicy.IsStuck(RetryPolicy.MaxRateLimitedAttempts, error));
        // Ancien comportement conservé pour les autres erreurs.
        Assert.True(RetryPolicy.IsStuck(3, "Instagram est injoignable pour le moment."));
        Assert.False(RetryPolicy.ShouldRetry(1, Now.AddHours(-5), "jeton expiré", Now));
    }
}
