using System.Net;
using System.Text.Json;
using Hub.Modules.Channels.Application.Decisions;
using Hub.Modules.Channels.Application.Marketing;
using Hub.Modules.Channels.Application.Reels;
using Hub.Modules.Channels.Application.Planning;
using Hub.Modules.Channels.Domain;
using Hub.SharedKernel;
using Hub.SharedKernel.Email;
using Hub.SharedKernel.Tenancy;
using Hub.SharedKernel.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Hub.Modules.Channels.Application.Autopilot;

/// <summary>Calcul des créneaux de la semaine à venir.</summary>
public static class AutopilotSchedule
{
    public const int HorizonDays = 7;

    /// <summary>Rythme maximal : 21 publications par semaine, soit jusqu'à 3 par jour (communication soutenue).</summary>
    public const int MaxPostsPerWeek = 21;

    /// <summary>Heures des publications quand il y en a plusieurs le même jour : matin et soir, ou matin, midi et soir.</summary>
    public static int[] Waves(int perDay) => perDay switch { <= 1 => [], 2 => [9, 18], _ => [8, 12, 19] };

    /// <summary>Publications par jour au plus pour un rythme hebdomadaire (1 jusqu'à 7 par semaine, puis 2, puis 3).</summary>
    public static int PerDay(int postsPerWeek) => Math.Clamp((int)Math.Ceiling(postsPerWeek / 7.0), 1, 3);

    /// <summary>
    /// Créneaux où placer les publications manquantes, sur les 7 prochains jours, répartis sur la semaine.
    /// Jusqu'à 7 par semaine : une par jour au plus, à minuit (l'heure est choisie ensuite selon le public visé).
    /// Au-delà : plusieurs par jour, chacune à une heure fixe différente (voir <see cref="Waves"/>).
    /// </summary>
    public static IReadOnlyList<DateTimeOffset> FreeDays(DateTimeOffset now, int postsPerWeek, int alreadyPlanned, IReadOnlyCollection<DateOnly> busyDays) =>
        FreeSlots(now, postsPerWeek, alreadyPlanned, busyDays.ToDictionary(d => d, _ => 1));

    public static IReadOnlyList<DateTimeOffset> FreeSlots(DateTimeOffset now, int postsPerWeek, int alreadyPlanned, IReadOnlyDictionary<DateOnly, int> busyCount)
    {
        postsPerWeek = Math.Clamp(postsPerWeek, 1, MaxPostsPerWeek);
        var need = postsPerWeek - alreadyPlanned;
        if (need <= 0) return [];
        var perDay = PerDay(postsPerWeek);
        var waves = Waves(perDay);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, BusinessTime.Zone).DateTime);

        // Places libres, jour par jour : (jour, rang de la publication dans la journée).
        var free = Enumerable.Range(1, HorizonDays).Select(today.AddDays)
            .SelectMany(d => Enumerable.Range(busyCount.GetValueOrDefault(d), Math.Max(0, perDay - busyCount.GetValueOrDefault(d))).Select(rank => (Day: d, Rank: rank)))
            .ToList();
        if (free.Count == 0) return [];
        need = Math.Min(need, free.Count);
        return Enumerable.Range(0, need)
            .Select(k => free[(int)Math.Floor((k + 0.5) * free.Count / need)])
            .Distinct()
            .Select(s => BusinessTime.FromLocal(s.Day.ToDateTime(perDay == 1 ? TimeOnly.MinValue : new TimeOnly(waves[Math.Min(s.Rank, waves.Length - 1)], 0))))
            .ToList();
    }

    /// <summary>
    /// Fin de la période à préparer : le dimanche de la semaine qui contient J+4.
    /// Le jeudi, c'est le dimanche de la semaine suivante (toute la semaine suivante est prête) ;
    /// en début de semaine, c'est le dimanche qui vient.
    /// </summary>
    public static DateOnly HorizonEnd(DateOnly today)
    {
        var d = today.AddDays(4);
        return d.AddDays(-(((int)d.DayOfWeek + 6) % 7)).AddDays(6);
    }

    /// <summary>
    /// Créneaux à remplir de demain jusqu'à <see cref="HorizonEnd"/>, semaine par semaine (lundi à dimanche) :
    /// chaque semaine reçoit son rythme (au prorata des jours restants), moins ce que le pilote y a déjà prévu.
    /// </summary>
    /// <param name="busyCount">Publications déjà prévues par jour (toutes).</param>
    /// <param name="plannedCount">Publications du pilote déjà prévues par jour.</param>
    public static IReadOnlyList<DateTimeOffset> WeekSlots(DateTimeOffset now, int postsPerWeek,
        IReadOnlyDictionary<DateOnly, int> busyCount, IReadOnlyDictionary<DateOnly, int> plannedCount)
    {
        postsPerWeek = Math.Clamp(postsPerWeek, 1, MaxPostsPerWeek);
        var perDay = PerDay(postsPerWeek);
        var waves = Waves(perDay);
        var today = LocalDay(now);
        var first = today.AddDays(1);
        var end = HorizonEnd(today);
        var result = new List<DateTimeOffset>();
        for (var monday = first.AddDays(-(((int)first.DayOfWeek + 6) % 7)); monday <= end; monday = monday.AddDays(7))
        {
            var days = Enumerable.Range(0, 7).Select(monday.AddDays).Where(d => d >= first && d <= end).ToList();
            var target = (int)Math.Round(postsPerWeek * days.Count / 7.0, MidpointRounding.AwayFromZero);
            var need = target - days.Sum(d => plannedCount.GetValueOrDefault(d));
            if (need <= 0) continue;
            var free = days
                .SelectMany(d => Enumerable.Range(busyCount.GetValueOrDefault(d), Math.Max(0, perDay - busyCount.GetValueOrDefault(d))).Select(rank => (Day: d, Rank: rank)))
                .ToList();
            if (free.Count == 0) continue;
            need = Math.Min(need, free.Count);
            result.AddRange(Enumerable.Range(0, need)
                .Select(k => free[(int)Math.Floor((k + 0.5) * free.Count / need)])
                .Distinct()
                .Select(x => BusinessTime.FromLocal(x.Day.ToDateTime(perDay == 1 ? TimeOnly.MinValue : new TimeOnly(waves[Math.Min(x.Rank, waves.Length - 1)], 0)))));
        }
        return result;
    }

    public static DateOnly LocalDay(DateTimeOffset at) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, BusinessTime.Zone).DateTime);
}

/// <summary>
/// Une passe du pilote automatique pour l'entreprise courante : choisir les sujets, rédiger, illustrer,
/// puis créer les publications (à valider, ou programmées si l'entreprise l'autorise).
/// </summary>
internal sealed class AutopilotRunner(
    IDbContextFactory<ChannelsDbContext> factory,
    IAutopilotContextSource source,
    IAutopilotPlanner planner,
    IPostWriter writer,
    IPostVisualDesigner designer,
    IVisualRenderer renderer,
    IVisualStore store,
    IEmailSender email,
    AutopilotProgress progress,
    ITenantContext tenant,
    DecisionJournal decisions,
    IReelService reels,
    Microsoft.Extensions.Options.IOptions<DecisionOptions> decisionOptions,
    Microsoft.Extensions.Options.IOptions<ReelOptions> reelOptions,
    TimeProvider clock,
    ILogger<AutopilotRunner> logger)
{
    /// <summary>Délai de grâce : une proposition non validée 2 h après son heure est marquée « Non publiée ».</summary>
    public static readonly TimeSpan ApprovalGrace = TimeSpan.FromHours(2);

    /// <summary>Propositions jamais validées dont l'heure est passée : marquées « Non publiée » (visibles), jamais effacées en silence.</summary>
    internal static async Task<int> ExpireAsync(ChannelsDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        var stale = await db.Posts.Where(p => p.Status == PostStatus.AwaitingApproval && p.ScheduledAt < now - ApprovalGrace).ToListAsync(ct);
        foreach (var post in stale) post.Status = PostStatus.Expired;
        return stale.Count;
    }
    public const string Author = "Pilote automatique";

    /// <summary>
    /// Redressement : les publications du pilote à venir et pas encore publiées sont remplacées par de nouvelles,
    /// préparées avec les formats publicitaires variés. Les publications écrites à la main ne sont jamais touchées.
    /// </summary>
    /// <param name="onlyOldFormat">Vrai : seulement celles préparées avant les formats (redressement automatique).</param>
    /// <returns>Nombre de publications remplacées par de nouvelles.</returns>
    public async Task<Result<int>> RedoUpcomingAsync(bool onlyOldFormat, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        await using (var db = await factory.CreateDbContextAsync(ct))
        {
            var old = await RedoCandidates(db.Posts, now, onlyOldFormat).ToListAsync(ct);
            if (old.Count == 0) return Result<int>.Success(0);
            foreach (var post in old) post.Status = PostStatus.Cancelled;
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Redressement : {Count} publication(s) du pilote à refaire", old.Count);
        }
        return await RunAsync(force: true, ct);
    }

    /// <summary>
    /// Publications du pilote pas encore publiées, de demain à la fin de la semaine préparée :
    /// exactement les jours que le pilote sait remplir à nouveau (celles d'aujourd'hui sont gardées).
    /// </summary>
    internal static IQueryable<Post> RedoCandidates(IQueryable<Post> posts, DateTimeOffset now, bool onlyOldFormat)
    {
        var today = AutopilotSchedule.LocalDay(now);
        var from = BusinessTime.FromLocal(today.AddDays(1).ToDateTime(TimeOnly.MinValue));
        var to = BusinessTime.FromLocal(today.AddDays(AutopilotSchedule.HorizonDays + 1).ToDateTime(TimeOnly.MinValue));
        var query = posts.Where(p => p.FromAutopilot
                                     && (p.Status == PostStatus.AwaitingApproval || p.Status == PostStatus.Scheduled)
                                     && p.PublishedAt == null
                                     && p.ScheduledAt > from && p.ScheduledAt < to);
        return onlyOldFormat ? query.Where(p => p.Format == null) : query;
    }

    /// <param name="planId">Aperçu d'une campagne pas encore démarrée : ses thèmes et piliers sont utilisés à la place du plan en cours.</param>
    public async Task<Result<int>> RunAsync(bool force, CancellationToken ct = default, Guid? planId = null)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var settings = await db.AutopilotSettings.FirstOrDefaultAsync(ct);
        if (settings is null || (!settings.Enabled && !force))
        {
            progress.Finish(tenant.TenantId, "La préparation automatique est en pause.", failed: false);
            return Result<int>.Success(0);
        }

        var now = clock.GetUtcNow();
        // Jusqu'au dimanche de la semaine qui contient J+4 (le jeudi : toute la semaine suivante).
        var horizonEnd = BusinessTime.FromLocal(AutopilotSchedule.HorizonEnd(AutopilotSchedule.LocalDay(now)).AddDays(1).ToDateTime(TimeOnly.MinValue));
        await ExpireAsync(db, now, ct);

        var upcoming = await db.Posts.AsNoTracking()
            .Where(p => p.Status != PostStatus.Cancelled && p.Status != PostStatus.Expired
                        && (p.ScheduledAt ?? p.PublishedAt) >= now.AddHours(-12) && (p.ScheduledAt ?? p.PublishedAt) < horizonEnd)
            .Select(p => new { p.FromAutopilot, At = p.ScheduledAt ?? p.PublishedAt, p.Status })
            .ToListAsync(ct);
        var busy = upcoming.Where(p => p.At is not null).GroupBy(p => AutopilotSchedule.LocalDay(p.At!.Value)).ToDictionary(g => g.Key, g => g.Count());
        var planned = upcoming.Where(p => p.FromAutopilot && p.At > now).GroupBy(p => AutopilotSchedule.LocalDay(p.At!.Value)).ToDictionary(g => g.Key, g => g.Count());
        var slots = AutopilotSchedule.WeekSlots(now, settings.PostsPerWeek, busy, planned);

        var (created, problems) = await FillAsync(db, settings, slots, now, ct, planId);

        settings.LastRunAt = now;
        settings.LastRunSummary = Summary(created, problems);
        await db.SaveChangesAsync(ct);
        if (slots.Count == 0) progress.Finish(tenant.TenantId, settings.LastRunSummary, failed: false);
        logger.LogInformation("Pilote automatique : {Summary}", settings.LastRunSummary);

        if (created > 0 && !settings.PublishWithoutApproval) await NotifyAsync(created, ct);
        return problems.Count > 0 && created == 0 ? Result<int>.Failure(settings.LastRunSummary) : Result<int>.Success(created);
    }

    /// <summary>
    /// Rappel de fin de journée : les publications de demain qui attendent encore l'accord (un courriel par jour au plus).
    /// </summary>
    public async Task<int> RemindAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var settings = await db.AutopilotSettings.FirstOrDefaultAsync(ct);
        var today = BusinessTime.Today(clock);
        if (settings is null || settings.LastReminderOn == today) return 0;
        var from = BusinessTime.FromLocal(today.AddDays(1).ToDateTime(TimeOnly.MinValue));
        var to = BusinessTime.FromLocal(today.AddDays(2).ToDateTime(TimeOnly.MinValue));
        var count = await db.Posts.CountAsync(p => p.Status == PostStatus.AwaitingApproval && p.ScheduledAt >= from && p.ScheduledAt < to, ct);
        settings.LastReminderOn = today;
        await db.SaveChangesAsync(ct);
        if (count == 0) return 0;

        var context = await source.GetAsync(ct);
        if (string.IsNullOrWhiteSpace(context.AdminEmail)) return count;
        var link = $"{(context.SiteUrl ?? "").TrimEnd('/')}/admin/marketing";
        var html = $"""
            <p>Bonjour,</p>
            <p><strong>{count} publication(s)</strong> de {WebUtility.HtmlEncode(context.CompanyName)} doivent partir <strong>demain</strong> et attendent encore votre accord.</p>
            <p>Sans accord, elles ne partiront pas.</p>
            <p><a href="{WebUtility.HtmlEncode(link)}">Ouvrir le calendrier et tout approuver</a></p>
            """;
        var sent = await email.SendAsync(new EmailMessage(context.AdminEmail, $"Demain : {count} publication(s) attendent votre accord", html), ct);
        if (sent.IsFailure) logger.LogWarning("Rappel de validation non envoyé : {Error}", sent.Error);
        return count;
    }

    internal static string Summary(int created, IReadOnlyCollection<string> problems) =>
        (created == 0 && problems.Count == 0
            ? "La semaine est déjà couverte : rien à ajouter."
            : $"{created} publication(s) préparée(s)." + (problems.Count > 0 ? " Problèmes : " + string.Join(" ; ", problems.Distinct()) : ""))
        .Truncate(1000);

    /// <summary>
    /// Remplace une publication du pilote pas encore parue par une nouvelle, au même créneau
    /// (autre sujet, autre texte, autre image).
    /// </summary>
    public async Task<Result> ReplaceAsync(Guid postId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var settings = await db.AutopilotSettings.FirstOrDefaultAsync(ct);
        if (settings is null) return Result.Failure("Le pilote automatique n'est pas encore réglé.");
        var post = await db.Posts.FirstOrDefaultAsync(p => p.Id == postId, ct);
        if (post is null || post.Status is not (PostStatus.AwaitingApproval or PostStatus.Scheduled or PostStatus.Draft or PostStatus.Expired))
            return Result.Failure("Seule une publication pas encore parue peut être remplacée.");
        var now = clock.GetUtcNow();
        var at = post.ScheduledAt is { } when && when > now.AddMinutes(30) ? when : now.AddHours(2);
        // Créneau à son heure exacte (pas minuit), pour que la nouvelle parte au même moment.
        if (TimeZoneInfo.ConvertTime(at, BusinessTime.Zone).TimeOfDay == TimeSpan.Zero) at = at.AddMinutes(1);
        var previous = post.Status;
        post.Status = PostStatus.Cancelled;
        await db.SaveChangesAsync(ct);

        var (created, problems) = await FillAsync(db, settings, [at], now, ct);
        if (created == 0)
        {
            post.Status = previous; // rien de neuf : l'ancienne publication reste en place
            await db.SaveChangesAsync(ct);
            return Result.Failure("Impossible de préparer une nouvelle publication : " + string.Join(" ; ", problems.Distinct()));
        }
        return Result.Success();
    }

    /// <summary>
    /// Prépare une publication par créneau : sujets, textes, images. Chaque publication est enregistrée dès qu'elle est prête
    /// (une panne en cours de route garde les précédentes), et l'avancement est visible dans le calendrier.
    /// </summary>
    private async Task<(int Created, List<string> Problems)> FillAsync(
        ChannelsDbContext db, AutopilotSettings settings, IReadOnlyList<DateTimeOffset> slots, DateTimeOffset now, CancellationToken ct, Guid? planId = null)
    {
        var created = 0;
        var problems = new List<string>();
        if (slots.Count == 0) return (0, problems);
        // Campagne servie : l'aperçu demandé, sinon la campagne en cours.
        var campaignId = planId ?? await db.MarketingPlans.AsNoTracking().Where(p => p.Status == PlanStatus.Active).Select(p => (Guid?)p.Id).FirstOrDefaultAsync(ct);
        progress.Start(tenant.TenantId, slots.Count, now, campaignId);
        try
        {
            var context = await source.GetAsync(ct);
            var history = await HistoryAsync(db, ct);
            var audiences = AutopilotService.ReadAudiences(settings.AudiencesJson);
            var brief = await BriefAsync(db, slots, ct, planId);

            // Variété : formats et scènes des dernières publications (même pas encore parues), à ne pas répéter.
            var recent = await db.Posts.AsNoTracking()
                .Where(p => p.Status != PostStatus.Cancelled && p.FromAutopilot)
                .OrderByDescending(p => p.ScheduledAt ?? p.PublishedAt)
                .Take(20)
                .Select(p => new { p.Format, p.SceneNote })
                .ToListAsync(ct);
            var memory = await CreativeMemoryAsync(db, settings, ct);
            var recentImages = memory.RecentImageUrls.ToList();
            var recentStyles = memory.RecentStyles.ToList();
            var pillars = Enumerable.Range(0, slots.Count).Select(i => brief?.SlotPillars.ElementAtOrDefault(i)).ToList();
            var formats = CreativeFormats.Assign(pillars, recent.Select(p => p.Format).ToList(), Random.Shared);
            var recentScenes = recent.Where(p => p.SceneNote != null).Select(p => p.SceneNote!).Take(10).ToList();

            var plan = await planner.PlanAsync(new AutopilotPlanRequest(context, audiences, slots, history, settings.Guidelines, now, brief, formats), ct);
            if (plan.IsFailure)
            {
                problems.Add(plan.Error!);
                return (0, problems);
            }
            var channels = AutopilotService.ReadChannels(settings.Channels);
            // Reels : au moins la part choisie, un par jour au plus ; publications et types tirés au hasard (journal de Kairos).
            var reelPlan = await ReelPlanAsync(db, settings, plan.Value!.Select(p => new ReelSlot(p.At, p.Format)).ToList(), ct);
            var index = -1;
            foreach (var item in plan.Value!)
            {
                index++;
                // Campagne arrêtée ou abandonnée pendant la préparation : on s'arrête là.
                if (campaignId is { } cid && !await db.MarketingPlans.AsNoTracking().AnyAsync(
                        p => p.Id == cid && (p.Status == PlanStatus.Active || (planId != null && p.Status == PlanStatus.Draft)), ct))
                {
                    problems.Add("campagne arrêtée pendant la préparation");
                    break;
                }
                // Exploration (journal des décisions) : une part des créneaux est tirée au hasard, avec sa probabilité.
                var explored = PublicationDecisions.Explore(item.At, decisionOptions.Value.ExplorationRate, Random.Shared, clock.GetUtcNow());
                var planned = explored.Explored ? item with { At = explored.At } : item;
                var post = await PrepareAsync(planned, context, settings, channels, recentScenes,
                    memory with { RecentImageUrls = recentImages.Take(10).ToList(), RecentStyles = recentStyles.Take(10).ToList() }, problems, ct);
                if (post is not null)
                {
                    // Aperçu d'une campagne pas encore démarrée : rien ne part avant le démarrage.
                    if (planId is not null) post.Value.Post.Status = PostStatus.AwaitingApproval;
                    post.Value.Post.PlanId = campaignId;
                    var media = reelPlan.ElementAtOrDefault(index);
                    if (media is { IsReel: true }) post.Value.Post.ReelKind = media.Kind;
                    if (post.Value.Post.SceneNote is { } scene) recentScenes.Insert(0, scene);
                    if (post.Value.Post.ImageUrl is { } url) recentImages.Insert(0, url);
                    if (post.Value.Post.ArtStyle is { } style) recentStyles.Insert(0, style);
                    db.Posts.Add(post.Value.Post);
                    db.PostTargets.AddRange(post.Value.Targets);
                    await decisions.RecordAsync(db, post.Value.Post, post.Value.Targets.Select(t => t.Channel),
                        explored.Explored ? DecisionPolicy.Exploration : DecisionPolicy.Ai,
                        explored.Explored ? "Créneau" : null, explored.Propensity, ct, media);
                    await db.SaveChangesAsync(ct);
                    created++;
                }
                progress.Step(tenant.TenantId, created);
            }
            // Les vidéos des Reels se préparent tout de suite (le gardien reprend celles qui restent).
            if (created > 0 && reelPlan.Any(m => m.IsReel))
            {
                try { await reels.RenderPendingAsync(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { logger.LogWarning(ex, "Préparation des Reels reportée au gardien"); }
            }
            return (created, problems);
        }
        finally
        {
            progress.Finish(tenant.TenantId, Summary(created, problems), failed: created == 0 && problems.Count > 0);
        }
    }

    private async Task<IReadOnlyList<MediaChoice>> ReelPlanAsync(ChannelsDbContext db, AutopilotSettings settings,
        IReadOnlyList<ReelSlot> slots, CancellationToken ct)
    {
        if (settings.ReelSharePercent <= 0 || slots.Count == 0 || !reels.IsAvailable) return [];
        var from = slots.Min(s => s.At).AddDays(-2);
        var to = slots.Max(s => s.At).AddDays(2);
        var reelDays = (await db.Posts.AsNoTracking()
                .Where(p => p.ReelKind != null && p.Status != PostStatus.Cancelled && p.Status != PostStatus.Expired
                    && p.ScheduledAt >= from && p.ScheduledAt <= to)
                .Select(p => p.ScheduledAt!.Value).ToListAsync(ct))
            .Select(ReelPlanner.DayOf).ToHashSet();
        var budget = await reels.BudgetAsync(ct);
        var aiReels = reels.AiConfigured && reels.AiCostPerReel > 0 ? (int)Math.Floor(budget.Remaining / reels.AiCostPerReel) : 0;
        return ReelPlanner.Assign(slots, settings.ReelSharePercent, reelDays, new ReelCapacity(aiReels, reels.StockConfigured),
            Random.Shared, reelOptions.Value.MaxPerDay);
    }

    private async Task<(Post Post, List<PostTarget> Targets)?> PrepareAsync(
        PlannedPost item, AutopilotContext context, AutopilotSettings settings, IReadOnlyList<ChannelType> channels,
        IReadOnlyList<string> recentScenes, CreativeMemory memory, List<string> problems, CancellationToken ct)
    {
        var audience = AutopilotService.ReadAudiences(settings.AudiencesJson).FirstOrDefault(a => a.Name == item.Audience);
        // Le public n'est transmis qu'à l'IA : les modèles de texte sans IA reprendraient la consigne mot pour mot.
        var details = writer.UsesAi
            ? $"{item.Angle}\nPublic visé : {item.Audience}{(audience is null ? "" : " — " + audience.Description)}. Adresse-toi à ce public."
              + (item.Pillar is null ? "" : $"\nPilier de contenu : {item.Pillar}.")
            : item.Angle;
        var format = CreativeFormats.Find(item.Format);
        var hook = CreativeFormats.Hooks[Random.Shared.Next(CreativeFormats.Hooks.Length)];
        var idea = new PostIdea(context.CompanyName, context.City, item.Topic, details, item.Tone, ChannelType.Facebook,
            Technique: format?.Copy, Hook: hook);
        var text = await writer.SuggestAsync(idea, ct);
        PostSuggestion suggestion;
        if (text.IsSuccess) suggestion = text.Value![0];
        else
        {
            // L'IA ne répond pas (clé refusée, panne) : texte de secours, la publication part quand même. Le problème est signalé.
            var note = AiProblem(text.Error!);
            if (!problems.Contains(note)) problems.Add(note);
            suggestion = writer.Fallback(idea with { Details = item.Angle })[0];
        }

        var imageUrl = item.ImageUrl;
        var visualKind = "Importée";
        var visual = await designer.DesignAsync(new VisualIdea(context.CompanyName, context.Phone, context.PrimaryColor, context.AccentColor,
            item.Topic, suggestion.Text, item.Facts, item.Style, Audience: item.Audience, Site: context.SiteUrl,
            Format: item.Format, AvoidScenes: recentScenes, Memory: memory,
            LogoUrl: context.LogoUrl, LogoOnDarkUrl: context.LogoOnDarkUrl, Season: context.Season), ct);
        if (visual.IsSuccess && (visual.Value!.Png ?? (visual.Value.Svg is { } svg ? renderer.RenderPng(svg) : null)) is { } png)
        {
            var saved = await store.SavePngAsync(png, ct);
            if (saved.IsSuccess)
            {
                imageUrl = saved.Value;
                visualKind = visual.Value.Svg is null ? "Photo" : "Illustration";
            }
            else problems.Add(saved.Error!);
        }
        else if (visual.IsFailure)
        {
            problems.Add(visual.Error!);
        }

        var post = new Post
        {
            Title = item.Topic.Truncate(200),
            Message = suggestion.Text,
            LinkPath = item.LinkPath,
            ImageUrl = imageUrl,
            Audience = item.Audience.Truncate(100),
            VisualKind = imageUrl is null ? null : visualKind,
            Theme = item.Style,
            Pillar = item.Pillar?.Truncate(40),
            Format = (visual.IsSuccess ? visual.Value!.Format : null) ?? item.Format,
            SceneNote = visual.IsSuccess ? visual.Value!.Scene?.Truncate(400) : null,
            ArtStyle = visual.IsSuccess ? visual.Value!.ArtStyle : null,
            FromAutopilot = true,
            CreatedBy = Author,
            AiModel = suggestion.Model,
            Campaign = TrackedLink.NewCampaign(item.Topic, item.At),
            ScheduledAt = item.At,
            Status = settings.PublishWithoutApproval ? PostStatus.Scheduled : PostStatus.AwaitingApproval,
        };
        return (post, channels.Select(c => new PostTarget { PostId = post.Id, Channel = c }).ToList());
    }

    /// <summary>Les 10 dernières images et leurs styles (publications non refusées), et les styles désactivés.</summary>
    internal static async Task<CreativeMemory> CreativeMemoryAsync(ChannelsDbContext db, AutopilotSettings? settings, CancellationToken ct)
    {
        var recent = await db.Posts.AsNoTracking()
            .Where(p => p.Status != PostStatus.Cancelled && p.Status != PostStatus.Expired && p.ImageUrl != null)
            .OrderByDescending(p => p.ScheduledAt ?? p.PublishedAt ?? p.CreatedAt)
            .Take(10)
            .Select(p => new { p.ImageUrl, p.ArtStyle })
            .ToListAsync(ct);
        return new CreativeMemory(
            recent.Select(p => p.ImageUrl!).ToList(),
            recent.Where(p => p.ArtStyle != null).Select(p => p.ArtStyle!).ToList(),
            CreativeStyles.Parse(settings?.DisabledStyles).ToHashSet());
    }

    /// <summary>
    /// Plan marketing actif à cette date : l'étape en cours et le pilier de chaque créneau,
    /// choisi pour se rapprocher de la répartition visée sur l'étape.
    /// </summary>
    private async Task<PlanBrief?> BriefAsync(ChannelsDbContext db, IReadOnlyList<DateTimeOffset> slots, CancellationToken ct, Guid? planId = null)
    {
        var plan = planId is { } id
            ? await db.MarketingPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct)
            : await db.MarketingPlans.AsNoTracking().FirstOrDefaultAsync(p => p.Status == PlanStatus.Active, ct);
        if (plan is null || slots.Count == 0) return null;
        var day = AutopilotSchedule.LocalDay(slots[0]);
        var phase = PlanLogic.PhaseAt(PlanLogic.Phases(plan.PhasesJson), day);
        if (phase is null) return null;
        var pillars = PlanLogic.Pillars(plan.PillarsJson);
        var from = BusinessTime.FromLocal(phase.From.ToDateTime(TimeOnly.MinValue));
        var to = BusinessTime.FromLocal(phase.To.AddDays(1).ToDateTime(TimeOnly.MinValue));
        var used = await db.Posts.AsNoTracking()
            .Where(p => p.Pillar != null && p.Status != PostStatus.Cancelled && p.Status != PostStatus.Failed
                        && (p.ScheduledAt ?? p.PublishedAt) >= from && (p.ScheduledAt ?? p.PublishedAt) < to)
            .GroupBy(p => p.Pillar!)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        return new PlanBrief(plan.Objective, phase, pillars, PlanLogic.AssignPillars(pillars, used, slots.Count));
    }

    private async Task<IReadOnlyList<AutopilotHistory>> HistoryAsync(ChannelsDbContext db, CancellationToken ct)
    {
        var recent = await db.Posts.AsNoTracking()
            .Where(p => p.Status == PostStatus.Published || p.Status == PostStatus.PartiallyPublished)
            .OrderByDescending(p => p.PublishedAt).Take(30)
            .Select(p => new { p.Id, p.Title, p.Audience, p.PublishedAt, p.Campaign, p.Theme, p.Pillar, p.Format })
            .ToListAsync(ct);
        if (recent.Count == 0) return [];
        var results = await source.GetResultsAsync(recent.Select(p => p.Campaign).ToList(), ct);
        var ids = recent.Select(p => p.Id).ToList();
        var stats = await db.PostStats.AsNoTracking().Where(s => ids.Contains(s.PostId))
            .GroupBy(s => s.PostId)
            .Select(g => new { PostId = g.Key, Reach = g.Sum(s => s.Reach), Interactions = g.Sum(s => s.Interactions) })
            .ToDictionaryAsync(s => s.PostId, ct);
        return recent.Select(p =>
        {
            var r = results.GetValueOrDefault(p.Campaign);
            var s = stats.GetValueOrDefault(p.Id);
            return new AutopilotHistory(p.Title, p.Audience, p.PublishedAt, r.Visits, r.Leads, r.Won, p.Theme,
                s?.Reach ?? 0, s?.Interactions ?? 0, p.Pillar, p.Format);
        }).ToList();
    }

    /// <summary>Message du problème d'IA, repérable par le gardien (« IA indisponible »).</summary>
    internal static string AiProblem(string error) => $"IA indisponible, textes de secours utilisés : {error}";

    private async Task NotifyAsync(int count, CancellationToken ct)
    {
        var context = await source.GetAsync(ct);
        if (string.IsNullOrWhiteSpace(context.AdminEmail)) return;
        var link = $"{(context.SiteUrl ?? "").TrimEnd('/')}/admin/marketing";
        var html = $"""
            <p>Bonjour,</p>
            <p>Le pilote automatique a préparé <strong>{count} publication(s)</strong> pour {WebUtility.HtmlEncode(context.CompanyName)} cette semaine.</p>
            <p>Elles attendent votre accord : ouvrez le calendrier, relisez-les, puis cliquez « Tout approuver » (ou approuvez-les une par une).</p>
            <p><a href="{WebUtility.HtmlEncode(link)}">Ouvrir le calendrier</a></p>
            <p style="color:#666;font-size:13px">Sans votre accord, aucune ne sera publiée.</p>
            """;
        var sent = await email.SendAsync(new EmailMessage(context.AdminEmail, $"{count} publication(s) à valider", html), ct);
        if (sent.IsFailure) logger.LogWarning("Pilote automatique : courriel non envoyé ({Error})", sent.Error);
    }
}

internal static class StringExtensions
{
    public static string Truncate(this string s, int max) => s.Length <= max ? s : s[..max];
}
