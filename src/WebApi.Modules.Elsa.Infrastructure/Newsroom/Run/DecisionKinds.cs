using System.Globalization;
using System.Text.Json;
using soft.square.net.WebApi.Contracts.Decisions;
using soft.square.net.WebApi.Modules.Elsa.Infrastructure.Decisions;

namespace soft.square.net.WebApi.Modules.Elsa.Infrastructure.Newsroom.Run;

/// <summary>
/// The questions that authorize a workflow command, written by the module: title, what the answer lets happen, the
/// choices and their fields. A workflow's author can place such a question and time its reminders, and cannot word it,
/// so what a person reads is what their answer does.
/// </summary>
internal static class DecisionKinds
{
    public const string HandIn = "hand-in";
    public const string Review = "review";
    public const string HandOver = "hand-over";
    public const string Publish = "publish";
    /// <summary>Asked when Content's publish checks stopped what a <see cref="Publish"/> answer chose.</summary>
    public const string PublishChecks = "publish-checks";
    public const string TakeDown = "take-down";

    public static class Choices
    {
        public const string HandIn = "hand-in";
        public const string Approve = "approve";
        public const string Return = "return";
        public const string HandOver = "hand-over";
        public const string Keep = "keep";
        public const string Publish = "publish";
        public const string Schedule = "schedule";
        public const string TakeDown = "take-down";
        public const string PublishAnyway = "publish-anyway";
        public const string ScheduleAnyway = "schedule-anyway";
        public const string Leave = "leave";
    }

    public static class Fields
    {
        public const string Reason = "reason";
        public const string PublishAt = "publishAt";
        public const string TakeDownLater = "takeDownLater";
        public const string At = "at";
        public const string OverrideReason = "overrideReason";
    }

    private const int TitleLength = 80;
    private const string English = "en";
    private const string Arabic = "ar";

    /// <param name="checks">For <see cref="PublishChecks"/>: what the publish checks found.</param>
    public static DecisionQuestion Question(RunAuthorization authorization, string? postTitle, string? currentReviewer,
        IReadOnlyList<PublishCheckLine>? checks = null)
    {
        var name = Short(postTitle);
        var id = authorization.PostId.ToString(CultureInfo.InvariantCulture);
        var en = name is null ? $"post #{id}" : $"post #{id} \"{name}\"";
        var ar = name is null ? $"المادة رقم {id}" : $"المادة رقم {id} «{name}»";

        return authorization.Kind switch
        {
            HandIn => Build($"Hand in {en}", $"تسليم {ar}",
                $"If you choose \"Hand in\", the workflow marks {en} processed in your name. It then goes on to review, and you can no longer edit it unless it is sent back.",
                $"إذا اخترت «تسليم» فسيعلّم سير العمل {ar} كمعالَجة باسمك، ثم تنتقل إلى المراجعة ولن تتمكن من تعديلها ما لم تُعَد إليك.",
                [Choice(Choices.HandIn, "Hand in", "تسليم")]),
            Review => Build($"Review {en}", $"مراجعة {ar}",
                $"Your answer is carried out in your name on {en}, as it is when you open this question: \"Approve\" approves it; \"Send back\" returns it to its author.",
                $"تُنفَّذ إجابتك باسمك على {ar} بحالتها عند فتحك هذا السؤال: «اعتماد» يعتمدها، و«إعادة» تعيدها إلى كاتبها.",
                [Choice(Choices.Approve, "Approve", "اعتماد"), Choice(Choices.Return, "Send back", "إعادة", true)],
                Schema(Text(Fields.Reason, "Reason, if you send it back", "السبب عند الإعادة"))),
            HandOver => Build($"Hand over the review of {en}", $"نقل مراجعة {ar}",
                $"If you choose \"Hand over\", the review of {en} is taken from user {currentReviewer} and given to user {authorization.NewReviewer}, in your name. \"Keep\" changes nothing.",
                $"إذا اخترت «نقل المراجعة» فستُؤخذ مراجعة {ar} من المستخدم {currentReviewer} وتُسند إلى المستخدم {authorization.NewReviewer} باسمك. «إبقاء» لا يغيّر شيئًا.",
                [Choice(Choices.HandOver, "Hand over", "نقل المراجعة", true), Choice(Choices.Keep, "Keep", "إبقاء")]),
            Publish => Build($"Publish {en}", $"نشر {ar}",
                $"Your answer is carried out in your name on {en}, as it is when you open this question: \"Publish now\" puts it online; \"Schedule\" publishes it at the time you give; \"Send back\" returns it to its author.",
                $"تُنفَّذ إجابتك باسمك على {ar} بحالتها عند فتحك هذا السؤال: «نشر الآن» ينشرها فورًا، و«جدولة» تنشرها في الوقت الذي تحدده، و«إعادة» تعيدها إلى كاتبها.",
                [
                    Choice(Choices.Publish, "Publish now", "نشر الآن"), Choice(Choices.Schedule, "Schedule", "جدولة"),
                    Choice(Choices.Return, "Send back", "إعادة", true)
                ],
                Schema(
                    Moment(Fields.PublishAt, "Publish at (for \"Schedule\")", "وقت النشر (عند اختيار «جدولة»)"),
                    Text(Fields.Reason, "Reason, if you send it back", "السبب عند الإعادة"),
                    Flag(Fields.TakeDownLater, "Ask about taking it down later (for \"Publish now\")",
                        "السؤال لاحقًا عن إزالتها (عند اختيار «نشر الآن»)"))),
            PublishChecks => Build($"The publish checks stopped {en}", $"أوقفت فحوص النشر {ar}",
                $"Content's publish checks stopped publishing {en}. What they found:\n{Findings(checks, English)}\n" +
                "Someone who may publish despite the checks (content.publish-override) can choose \"Publish anyway\" or \"Schedule anyway\" with a reason: the post's history keeps it, and the findings. Anyone else can \"Send back\" the post to its author, or \"Leave it\": nothing is done, and the question is asked again once the post changes.",
                $"أوقفت فحوص النشر نشر {ar}. ما وجدته:\n{Findings(checks, Arabic)}\n" +
                "يستطيع من يملك صلاحية النشر رغم الفحوص (content.publish-override) أن يختار «نشر رغم ذلك» أو «جدولة رغم ذلك» مع ذكر السبب، ويُحفظ السبب والنتائج في سجل المادة. ويستطيع غيره «إعادة» المادة إلى كاتبها أو «تركها»: لا يُنفَّذ شيء، ويُعاد السؤال عند تغيّر المادة.",
                [
                    Choice(Choices.PublishAnyway, "Publish anyway", "نشر رغم ذلك"),
                    Choice(Choices.ScheduleAnyway, "Schedule anyway", "جدولة رغم ذلك"),
                    Choice(Choices.Return, "Send back", "إعادة", true),
                    Choice(Choices.Leave, "Leave it", "تركها")
                ],
                Schema(
                    Field(Fields.OverrideReason, new() { ["type"] = "string", ["x-multiline"] = true, ["maxLength"] = Run.PublishChecks.MaxReason },
                        "Why publish anyway (kept in the post's history)", "سبب النشر رغم الفحوص (يُحفظ في سجل المادة)"),
                    Moment(Fields.PublishAt, "Publish at (for \"Schedule anyway\")", "وقت النشر (عند اختيار «جدولة رغم ذلك»)"),
                    Text(Fields.Reason, "Reason, if you send it back", "السبب عند الإعادة"),
                    Flag(Fields.TakeDownLater, "Ask about taking it down later (for \"Publish anyway\")",
                        "السؤال لاحقًا عن إزالتها (عند اختيار «نشر رغم ذلك»)"))),
            TakeDown => Build($"Take down {en}", $"إزالة {ar} من النشر",
                $"If you choose \"Take down\", the published version of {en} is taken offline in your name: now, or at the time you give. Your right to do so is checked when it happens. A version published again meanwhile is left alone.",
                $"إذا اخترت «إزالة» فستُزال النسخة المنشورة من {ar} باسمك: الآن أو في الوقت الذي تحدده، ويُتحقق من صلاحيتك عند التنفيذ. أي نسخة يُعاد نشرها قبل ذلك تُترك كما هي.",
                [Choice(Choices.TakeDown, "Take down", "إزالة", true), Choice(Choices.Keep, "Keep it published", "إبقاؤها منشورة")],
                Schema(Moment(Fields.At, "Take down at (empty: now)", "وقت الإزالة (فارغ: الآن)"))),
            _ => throw new InvalidOperationException($"Unknown kind of decision '{authorization.Kind}'.")
        };
    }

    /// <summary>What an answer needs beyond what the schema can say: the field a choice cannot do without.</summary>
    public static IReadOnlyList<DecisionFieldError> Check(string kind, string choice,
        IReadOnlyDictionary<string, JsonElement> fields, DateTimeOffset now)
    {
        if (kind == Publish && choice == Choices.Schedule)
        {
            if (Time(fields, Fields.PublishAt) is not { } at) return [new(Fields.PublishAt, "required")];
            if (at <= now) return [new(Fields.PublishAt, "too-small")];
        }

        if (kind == PublishChecks && choice is Choices.PublishAnyway or Choices.ScheduleAnyway)
        {
            if (!fields.TryGetValue(Fields.OverrideReason, out var reason) || reason.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(reason.GetString()))
                return [new(Fields.OverrideReason, "required")];
            if (choice == Choices.ScheduleAnyway)
            {
                if (Time(fields, Fields.PublishAt) is not { } at) return [new(Fields.PublishAt, "required")];
                if (at <= now) return [new(Fields.PublishAt, "too-small")];
            }
        }

        if (kind == TakeDown && choice == Choices.TakeDown && Time(fields, Fields.At) is { } when && when <= now)
            return [new(Fields.At, "too-small")];
        return [];
    }

    /// <summary>Whether the choice publishes despite the publish checks, which only a holder of the override may answer.</summary>
    public static bool Overrides(string kind, string choice) =>
        kind == PublishChecks && choice is Choices.PublishAnyway or Choices.ScheduleAnyway;

    /// <summary>The override's reason as the answer gave it; null when there is none.</summary>
    public static string? OverrideReason(IReadOnlyDictionary<string, JsonElement> fields) =>
        fields.TryGetValue(Fields.OverrideReason, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString()?.Trim() is { Length: > 0 } reason
            ? reason
            : null;

    /// <summary>The findings as lines of the question's text.</summary>
    private static string Findings(IReadOnlyList<PublishCheckLine>? checks, string language)
    {
        if (checks is not { Count: > 0 })
            return language == Arabic ? "• لم تذكر الفحوص تفاصيل." : "• The checks gave no details.";
        var lines = checks.Take(Run.PublishChecks.MaxLines).Select(line =>
        {
            var level = (line.Level, language) switch
            {
                (PublishCheckLine.Blocks, Arabic) => "يمنع النشر",
                (PublishCheckLine.Missing, Arabic) => "لم يُجب",
                (PublishCheckLine.Warning, Arabic) => "تنبيه",
                (PublishCheckLine.Blocks, _) => "blocks",
                (PublishCheckLine.Missing, _) => "did not answer",
                _ => "warning"
            };
            var source = line.Rule is { Length: > 0 } rule ? $"{line.Check}: {rule}" : line.Check;
            var fix = line.Fix is { Length: > 0 } how ? (language == Arabic ? $" (الحل: {how})" : $" (fix: {how})") : "";
            return $"• [{level}] {source}: {line.Message}{fix}";
        }).ToList();
        if (checks.Count > Run.PublishChecks.MaxLines)
            lines.Add(language == Arabic
                ? $"• و{checks.Count - Run.PublishChecks.MaxLines} غيرها في صفحة المادة."
                : $"• and {checks.Count - Run.PublishChecks.MaxLines} more on the post's page.");
        return string.Join('\n', lines);
    }

    public static DateTimeOffset? Time(IReadOnlyDictionary<string, JsonElement> fields, string name) =>
        fields.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String &&
        DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
            ? time.ToUniversalTime()
            : null;

    /// <summary>The title is the writer's text: one line, without characters that could reorder or close the sentence.</summary>
    internal static string? Short(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var clean = new string(title.Where(c => !char.IsControl(c) &&
            CharUnicodeInfo.GetUnicodeCategory(c) is not (UnicodeCategory.Format or UnicodeCategory.LineSeparator
                or UnicodeCategory.ParagraphSeparator) &&
            c is not ('"' or '«' or '»')).ToArray()).Trim();
        if (clean.Length == 0) return null;
        return clean.Length > TitleLength ? clean[..TitleLength].TrimEnd() + "…" : clean;
    }

    private static DecisionQuestion Build(string titleEn, string titleAr, string messageEn, string messageAr,
        IReadOnlyList<DecisionChoice> choices, JsonElement? schema = null) =>
        new(new Dictionary<string, string> { ["en"] = titleEn, ["ar"] = titleAr }, choices)
        {
            Messages = new Dictionary<string, string> { ["en"] = messageEn, ["ar"] = messageAr },
            Schema = schema
        };

    private static DecisionChoice Choice(string key, string en, string ar, bool destructive = false) =>
        new(key, new Dictionary<string, string> { ["en"] = en, ["ar"] = ar }) { Destructive = destructive };

    private static KeyValuePair<string, object> Text(string key, string en, string ar) =>
        Field(key, new() { ["type"] = "string", ["x-multiline"] = true, ["maxLength"] = 1000 }, en, ar);

    private static KeyValuePair<string, object> Moment(string key, string en, string ar) =>
        Field(key, new() { ["type"] = "string", ["format"] = "date-time" }, en, ar);

    private static KeyValuePair<string, object> Flag(string key, string en, string ar) =>
        Field(key, new() { ["type"] = "boolean" }, en, ar);

    private static KeyValuePair<string, object> Field(string key, Dictionary<string, object> field, string en, string ar)
    {
        field["x-titles"] = new Dictionary<string, string> { ["en"] = en, ["ar"] = ar };
        return new(key, field);
    }

    private static JsonElement Schema(params KeyValuePair<string, object>[] fields) =>
        JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["type"] = "object",
            ["properties"] = new Dictionary<string, object>(fields)
        });
}
