using Hub.Modules.Channels.Domain;
using Microsoft.EntityFrameworkCore;

namespace Hub.Modules.Channels.Application.Marketing;

/// <summary>Dernier envoi connu d'un réseau : réussi ou non, avec son erreur.</summary>
public sealed record ChannelLastSend(ChannelType Channel, bool Succeeded, string? Error, int Attempts, DateTimeOffset At);

/// <summary>Un problème qui empêche le marketing de tourner, avec ce qu'il faut faire.</summary>
public sealed record SystemIssue(string Key, string Message);

/// <summary>
/// Bilan de santé du marketing (sans accès aux données, testable) : connexions expirées, limite d'appels,
/// IA refusée, plus rien qui part. Ce que les relances ne règlent pas doit être dit clairement à l'administrateur.
/// </summary>
public static class HealthCheck
{
    /// <summary>Sans publication partie depuis ce délai (pilote actif), quelque chose bloque.</summary>
    public static readonly TimeSpan SilenceAfter = TimeSpan.FromDays(2);

    public static IReadOnlyList<SystemIssue> Evaluate(IReadOnlyList<ChannelLastSend> lastSends, string? lastRunSummary, bool autopilotOn,
        DateTimeOffset? lastPublishedAt, DateTimeOffset now)
    {
        var issues = new List<SystemIssue>();

        // 1. Réseaux dont le dernier envoi a échoué pour de bon (connexion expirée, permission) ou qui limitent les appels.
        foreach (var send in lastSends.Where(s => !s.Succeeded))
        {
            var name = Name(send.Channel);
            if (RetryPolicy.IsRateLimited(send.Error))
            {
                if (send.Attempts >= 3)
                    issues.Add(new($"limite:{send.Channel}", $"{name} limite les appels de Hub depuis plusieurs heures : les publications sont relancées chaque heure. " +
                        "Si ça dure, l'application Meta doit passer l'examen d'accès avancé (limites plus hautes)."));
            }
            else if (RetryPolicy.IsPermanent(send.Error) || send.Error?.Contains("invalid_grant", StringComparison.OrdinalIgnoreCase) == true)
            {
                issues.Add(new($"connexion:{send.Channel}", $"{name} ne publie plus : {send.Error} Allez dans Canaux pour reconnecter."));
            }
        }

        // 2. L'IA ne répond pas : les textes de secours sont utilisés, mais il faut régler la clé.
        if (lastRunSummary is not null && lastRunSummary.Contains("IA indisponible", StringComparison.OrdinalIgnoreCase)
            || lastRunSummary?.Contains("L'IA n'a pas pu répondre", StringComparison.OrdinalIgnoreCase) == true)
        {
            var refused = lastRunSummary!.Contains("code 401", StringComparison.Ordinal) || lastRunSummary.Contains("code 403", StringComparison.Ordinal);
            issues.Add(new("ia", refused
                ? "La clé de l'IA (Claude) est refusée : créez une nouvelle clé sur console.anthropic.com (vérifiez aussi la facturation) " +
                  "et remplacez Anthropic__ApiKey dans les paramètres d'Azure. En attendant, les publications utilisent des textes de secours."
                : "L'IA (Claude) n'a pas répondu à la dernière préparation : les publications utilisent des textes de secours. " +
                  "Si ça se répète, vérifiez la clé et la facturation sur console.anthropic.com."));
        }

        // 3. Plus rien ne part alors que le pilote est actif.
        if (autopilotOn && lastPublishedAt is { } last && now - last >= SilenceAfter)
        {
            var days = (int)Math.Floor((now - last).TotalDays);
            issues.Add(new("silence", $"Aucune publication n'est partie depuis {days} jours alors que le pilote automatique est actif : " +
                "vérifiez le calendrier (publications à approuver ?) et les connexions dans Canaux."));
        }
        return issues;
    }

    /// <summary>Le bilan, à partir de la base : dernier envoi de chaque réseau (14 jours), dernière préparation, dernière publication.</summary>
    public static async Task<IReadOnlyList<SystemIssue>> EvaluateAsync(ChannelsDbContext db, AutopilotSettings? settings, DateTimeOffset now, CancellationToken ct)
    {
        var since = now.AddDays(-14);
        var sends = await db.PostTargets.AsNoTracking()
            .Where(t => t.UpdatedAt >= since && (t.Status == PostTargetStatus.Published || t.Status == PostTargetStatus.Failed))
            .Select(t => new { t.Channel, t.Status, t.Error, t.Attempts, t.UpdatedAt })
            .ToListAsync(ct);
        var last = sends.GroupBy(t => t.Channel)
            .Select(g => g.OrderByDescending(t => t.UpdatedAt).First())
            .Select(t => new ChannelLastSend(t.Channel, t.Status == PostTargetStatus.Published, t.Error, t.Attempts, t.UpdatedAt))
            .ToList();
        var lastPublished = await db.PostTargets.AsNoTracking().Where(t => t.Status == PostTargetStatus.Published)
            .MaxAsync(t => (DateTimeOffset?)t.PublishedAt, ct);
        return Evaluate(last, settings?.LastRunSummary, settings?.Enabled == true, lastPublished, now);
    }

    private static string Name(ChannelType channel) => channel switch
    {
        ChannelType.GoogleBusiness => "Google Business",
        _ => channel.ToString(),
    };
}
