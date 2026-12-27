using System.Globalization;
using System.Text.RegularExpressions;

namespace DeskBox.Helpers;

internal static partial class TodoNaturalDateParser
{
    // The language of a task can differ from both the app locale and the regional date format.
    // Keep groups semantic: all languages feed the same date arithmetic and draft model.
    private const string Start = @"(?<![\p{L}\p{M}_-[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}\p{IsHangulSyllables}]])";
    private const string End = @"(?![\p{L}\p{M}_-[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}\p{IsHangulSyllables}]])";

    private static Regex Pattern(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(60));

    private static string Words(string words) => Start + "(?:" + words + ")" + End;

    private static readonly Regex Arithmetic = Pattern(@"^\s*[\d\s.+()/×÷*%=-]+\s*$");
    private static readonly Regex ProtectedText = Pattern(
        @"《[^》\r\n]*》|〈[^〉\r\n]*〉|「[^」\r\n]*」|『[^』\r\n]*』|“[^”\r\n]*”|""[^""\r\n]*""|`[^`\r\n]*`|(?<!\w)'[^'\r\n]+'(?!\w)|(?:单号|订单号|编号|order\s*(?:id|no\.?))\s*[:：#]?\s*[\w./-]*\d[\d./:-]*|" +
        @"(?<!\d)\d+/\d+(?=\s*(?:[+*=×÷%]|杯|份|瓶|个|個|页|頁))|(?:\w+://|www\.|[a-z]:\\|\\\\)\S+|[^\s，,]*[.](?:docx?|xlsx?|pptx?|pdf|txt|md|exe|lnk|zip|png|jpg|csv)\b|(?<!\d)v?\d+(?:\.\d+){2,}(?!\d)");
    private static readonly Regex Request = Pattern(
        @"(?:请|請)?(?:帮我|幫我)?(?:提醒我|叫我|通知我|记得提醒我?|記得提醒我?|帮我记一下|幫我記一下|别忘了|別忘了)|リマインド(?:して)?|教えて|알려\s*줘|알림|" +
        Words(@"remind\s+me(?:\s+to)?|set\s+(?:a\s+)?reminder(?:\s+to)?|erinnere\s+mich|rappelle[- ]moi(?:\s+de)?|recuérdame|lembre[- ]me(?:\s+de)?|me\s+lembre|bana\s+hatırlat|hatırlat|напомни(?:\s+мне)?|ذكرني|ذكّرني|याद\s+दिलाना|याद\s+दिलाओ|মনে\s+করিয়ে\s+দাও|মনে\s+করিয়ে\s+দিও"));
    private static readonly Regex ReminderWord = Pattern(@"提醒|通知|" + Words("reminder|alarm"));
    private static readonly Regex NoReminder = Pattern(@"(?:不用|不必|不要|无需|無需|不|关闭|關閉)提醒(?:我)?|リマインドなし|알림\s*없이|" +
        Words(@"no reminder|don['’]t remind me|ohne erinnerung|sans rappel|sin recordatorio|sem lembrete|без напоминания|hatırlatma yok|بدون تذكير|बिना रिमाइंडर|রিমাইন্ডার ছাড়া"));
    private static readonly Regex Vague = Pattern(@"晚[点點](?:儿|兒)?|过一会儿?|過一會兒?|等一?[下会會]儿?|稍[后後]|あとで|나중에|" +
        Words(@"later|in a while|soon|später|plus tard|más tarde|mais tarde|позже|biraz sonra|لاحقًا|बाद में|পরে"));

    private static readonly Regex Day = Pattern(
        @"(?<after>后天|後天|明後日|모레|" + Words("day after tomorrow|übermorgen|après-demain|pasado mañana|depois de amanhã|послезавтра|öbür gün|بعد غد|परसों|পরশু") +
        @")|(?<tomorrow>明天|明日|明[早晚]|내일|" + Words("tomorrow|tmrw?|tmw|morgen|demain|mañana|amanhã|завтра|yarın|غد[اً]*|بكرة|कल|আগামীকাল|কাল") +
        @")|(?<today>今天|今日|今[早晚夜]|오늘|" + Words("today|tonight|heute|aujourd['’]hui|hoy|hoje|сегодня|bugün|اليوم|आज|আজ") + ")");
    private static readonly Regex Period = Pattern(
        @"(?<morning>清晨|早晨|早上|上午|[今明]早|午前|朝|오전|아침|" + Words("morning|morgens|vormittag|matin|por la mañana|de la mañana|de manhã|утром|sabah|صباح[ًا]*|सुबह|সকালে?") +
        @")|(?<noon>中午|正午|昼|정오|" + Words("noon|mittag|midi|mediodía|meio-dia|полдень|öğlen|ظهر[ًا]*|দুপুরে?") +
        @")|(?<afternoon>下午|午後|오후|" + Words("afternoon|nachmittag|après-midi|de la tarde|por la tarde|da tarde|à tarde|днём|öğleden sonra|بعد الظهر|عصر[ًا]*|दोपहर|বিকেলে?") +
        @")|(?<evening>晚上|傍晚|[今明]晚|今夜|夕方|夜|저녁|밤|" + Words("evening|tonight|night|abends?|soir|de la noche|à noite|вечером|akşam|مساء[ً]*|शाम|रात|রাতে?") +
        @")|(?<bed>睡前|临睡前|臨睡前|寝る前|자기 전|" + Words("bedtime|before bed|vor dem schlafen|avant de dormir|antes de dormir|перед сном|yatmadan önce|قبل النوم|सोने से पहले|ঘুমানোর আগে") +
        @")|(?<midnight>凌晨|午夜|" + Words("midnight") + ")");

    private static readonly Regex Frequency = Pattern(
        @"(?<work>工作日|平日|평일|" + Words("weekdays|every weekday|werktags|jours ouvrés|días laborables|dias úteis|по будням|hafta içi|أيام العمل|कार्यदिवस|কর্মদিবস") +
        @")|(?<weekend>每[個个]?[周週]末|毎週末|주말마다|" + Words("every weekend|weekends") +
        @")|(?<daily>每天|每日|毎日|매일|" + Words("every day|daily|täglich|tous les jours|cada día|todos los días|todos os dias|ежедневно|каждый день|her gün|كل يوم|हर दिन|रोज़?|প্রতিদিন") +
        @")|(?<weekly>每[個个]?[周週]|每星期|毎週|매주|" + Words("every week|weekly|wöchentlich|chaque semaine|cada semana|toda semana|еженедельно|her hafta|كل أسبوع|हर हफ्ते|প্রতি সপ্তাহে") +
        @")|(?<monthly>每[個个]?月|毎月|매월|" + Words("every month|monthly|monatlich|chaque mois|cada mes|todo mês|ежемесячно|her ay|كل شهر|हर महीने|প্রতি মাসে") + ")");

    private static readonly Lazy<Dictionary<string, DayOfWeek>> Weekdays = new(() =>
    {
        var names = new Dictionary<string, DayOfWeek>(StringComparer.OrdinalIgnoreCase);
        foreach (string locale in new[] { "en-US", "de-DE", "fr-FR", "es-ES", "pt-BR", "ru-RU", "tr-TR", "ar-SA", "hi-IN", "bn-BD", "ja-JP", "ko-KR" })
        {
            var format = CultureInfo.GetCultureInfo(locale).DateTimeFormat;
            foreach (var day in Enum.GetValues<DayOfWeek>())
            {
                names.TryAdd(format.GetDayName(day), day);
                if (locale == "en-US") names.TryAdd(format.GetAbbreviatedDayName(day), day);
            }
        }
        return names;
    });
    private static readonly Lazy<Regex> NamedDay = new(() => Pattern(
        @"(?:(?<every>every|jeden|chaque|cada|her|毎週|매주)|(?<next>next|nächsten|prochain|próximo|gelecek|来週|다음 주))?\s*" +
        @"(?<day>" + Words(string.Join("|", Weekdays.Value.Keys.OrderByDescending(x => x.Length).Select(Regex.Escape))) + ")"));
}
