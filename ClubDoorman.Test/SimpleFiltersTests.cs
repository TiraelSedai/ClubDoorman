namespace ClubDoorman.Test;

public class Tests
{
    [TestCase(">хром", false, TestName = "4ch quote")]
    [TestCase("привет", false, TestName = "CyrillicWord_NoLookAlikes")]
    [TestCase("приве7", false, TestName = "CyrillicWord_WithDigit")]
    [TestCase("вас3к", false, TestName = "CyrillicWord_WithMixedLookAlikes")]
    [TestCase("мирu", true, TestName = "MostlyCyrillicWord_WithLookAlikes")]
    [TestCase("Прuвет!", true, TestName = "MostlyCyrillicWord_WithLookAlikes2")]
    [TestCase("privет", false, TestName = "PartiallyCyrillicWord_WithLookAlikes")]
    [TestCase("hello", false, TestName = "PurelyNonCyrillicWord")]
    [TestCase("", false, TestName = "EmptyString")]
    [TestCase("д", false, TestName = "SingleCyrillicCharacter")]
    [TestCase("a", false, TestName = "SingleNonCyrillicCharacter")]
    [TestCase("ПриВет!", false, TestName = "CyrillicWord_WithPunctuation")]
    [TestCase("Ищy людeй в комaнду, прuятный заработоk, мuнuмум затpат по верменu, подpобностu в лuчку", true, TestName = "BigSentence")]
    [TestCase("Ищyлюдeйαπό", true, TestName = "Greek")]
    [TestCase("это русское слово и в нём есть", false, TestName = "Cyrillic Small Letter Io")]
    [TestCase("Именно так в этой сфере всë и устроено.", false, TestName = "Weird Letter Io")]
    [TestCase("хей", false, TestName = "IKratkoe")]
    [TestCase("адказ на пытанне хто вы з гэтай кнігі", false, TestName = "Belarus")]
    [TestCase("натомість використовують код альтернативних клієнтів", false, TestName = "Ukrainian")]
    [TestCase("їжа", false, TestName = "UkrainianYi")]
    [TestCase("Велико Търново, Зелено дърво", false, TestName = "Bulgarian")]
    [TestCase("Дорћол, Љекар, Њега", false, TestName = "Serbian")]
    [TestCase("1️⃣Документы 2️⃣Паспорт 3️⃣Нотариально", false, TestName = "KeycapEmojiBeforeWords")]
    [TestCase("❗️❗️❗️ Дорогие абитуриенты", false, TestName = "EmojiBeforeWords")]
    [TestCase("Документы✅️ Паспорт✅️", false, TestName = "EmojiAfterWords")]
    [TestCase("\u2935\uFE0FПодробности \u2935\uFE0FЗаписаться \u2935\uFE0FКонтакты", false, TestName = "ArrowEmojiBeforeWords")]
    [TestCase("\u2139\uFE0FПодробности \u2139\uFE0FЗаписаться \u2139\uFE0FКонтакты", false, TestName = "InfoEmojiBeforeWords")]
    [TestCase("①Документы ②Паспорт ③Нотариально", false, TestName = "CircledDigitsBeforeWords")]
    [TestCase("маникюр+педикюр стрижка+укладка брови+ресницы", false, TestName = "PlusBetweenWords")]
    [TestCase("мо\u0301локо хоро\u0301шая пого\u0301да", false, TestName = "CombiningAccents")]
    [TestCase("Аня\u3164", true, TestName = "HangulFillerHidesInWord")]
    [TestCase("најмање, пријављено, територији, србије, критеријум", false, TestName = "Serbian2")]
    public void HasLookAlikeSymbols_Tests(string word, bool expectedResult)
    {
        var result = SimpleFilters.FindAllRussianWordsWithLookalikeSymbols(word);
        Assert.That(result.Count > 0, Is.EqualTo(expectedResult), string.Join(", ", result));
    }

    [TestCase("привет", true)]
    [TestCase("hello", true)]
    [TestCase("hola", true)]
    [TestCase("hola!", false)]
    public void HasOnlyHelloWord_Tests(string message, bool expectedResult)
    {
        var result = SimpleFilters.HasOnlyHelloWord(message);
        Assert.That(result, Is.EqualTo(expectedResult));
    }

    [TestCase("это \u2014 тест", true, TestName = "EmDash")]
    [TestCase("это - тест", false, TestName = "HyphenMinus")]
    [TestCase("это \u2013 тест", false, TestName = "EnDash")]
    public void HasEmDash_Tests(string message, bool expectedResult)
    {
        var result = SimpleFilters.HasEmDash(message);
        Assert.That(result, Is.EqualTo(expectedResult));
    }

    [TestCase("так называемый «эксперт»", true, TestName = "Guillemets")]
    [TestCase("открывающая « без пары", true, TestName = "OpeningGuillemetOnly")]
    [TestCase("закрывающая » без пары", true, TestName = "ClosingGuillemetOnly")]
    [TestCase("так называемый \"эксперт\"", false, TestName = "StraightQuotes")]
    [TestCase("так называемый „эксперт“", false, TestName = "LowHighQuotes")]
    [TestCase("a << b >> c", false, TestName = "DoubleAngleBrackets")]
    public void HasGuillemets_Tests(string message, bool expectedResult)
    {
        var result = SimpleFilters.HasGuillemets(message);
        Assert.That(result, Is.EqualTo(expectedResult));
    }

    [TestCase("ვიღებთ შეკვეთებს 3D ბეჭდვაზე!", false, TestName = "GeorgianOffer")]
    [TestCase(
        "ვბეჭდავთ ყველაფერს: ფიგურებს 🎭, ლითოფანიებს ✨, დეკორს 🏺, სათადარიგო ნაწილებს ⚙️, სამაგიდო თამაშებს 🎲, 18+ კატეგორიის ნივთებს 🔞, брелოკებს NFC ჩიპით და QR კოდით 📱 და კიდევ ბევრ სხვას!",
        false,
        TestName = "GeorgianOfferWithEmojiAndMixedText"
    )]
    [TestCase("ᲥᲐᲠᲗᲣᲚᲘ", false, TestName = "GeorgianMtavruli")]
    [TestCase(
        "Տիեզերական ճարտարապետություն, արտաքին տիեզերքում բնակեցված միջավայրեր նախագծելու և կառուցելու տեսությունն ու գործնական ոլորտ։ Այն օգտվում է ճարտարապետության տարբեր մասնագիտացված ուղղություններից՝ ապահովելու համար, որ մարդիկ կարողանան ապրել և աշխատել տիեզերքում",
        false,
        TestName = "ArmenianArticle"
    )]
    public void HasUnwantedChars_Tests(string message, bool expectedResult)
    {
        var result = SimpleFilters.HasUnwantedChars(message);
        Assert.That(result, Is.EqualTo(expectedResult));
    }

    [TestCase]
    public void FormatStripped()
    {
        const string spam =
            "\u2068g\u2068o\u2068 \u2068f\u2068a\u2068\u2068\u2068\u2068\u2068\u2068\u2068s\u2068t\u2068\ud83e\udd71  F\u2068\u2068R\u2068\u2068E\u2068EC\u2068L\u2068\u2068A\u2068\u2068\u2068I\u2068\u2068M\u2068\u2068 N\u2068\u2068F\u2068\u2068\u2068T\u2068\u2068  I\u2068\u2068F \u2068\u2068\u2068AL\u2068\u2068RE\u2068\u2068A\u2068\u2068D\u2068Y 5\u2068\u20680\u2068\u20680\u2068\u20680\u2068\u2068\u2068\u2068/\u2068\u206850\u2068\u20680\u2068\u20680\u2068\u2068\u2068 \u2068yo\u2068u\u2068 ar\u2068e t\u2068\u2068o\u2068\u2068o \u2068l\u2068ate,\u2068 so\u2068r\u2068\u2068r\u2068y";
        var norm = TextProcessor.NormalizeText(spam);
        Assert.That(norm, Has.Length.LessThan(70));
    }

    [TestCase("🔥", true, TestName = "single emoji")]
    [TestCase("🔥🔥🔥", true, TestName = "multiple emoji")]
    [TestCase("🔥 🔥\n🔥", true, TestName = "emoji with whitespace")]
    [TestCase("♥️", true, TestName = "emoji with variation selector")]
    [TestCase("Поздравляю! 🔥", false, TestName = "text and emoji")]
    [TestCase("🔥!", false, TestName = "emoji and punctuation")]
    [TestCase("   \n\t", false, TestName = "whitespace only")]
    public void HasOnlyEmojis_Tests(string word, bool expectedResult)
    {
        var result = SimpleFilters.HasOnlyEmojis(word);
        Assert.That(result, Is.EqualTo(expectedResult), word);
    }

    [TestCase("ДЄТСКОЕ ТУТ — @lofelo5033bot", true, TestName = "bot mention")]
    [TestCase("Любимый @ahahastya :: @fStikBot", true, TestName = "sticker maker bot mention")]
    [TestCase("заходи t.me/+AbCdEf123", true, TestName = "private group invite")]
    [TestCase("https://t.me/lofelo5033bot", true, TestName = "bot link")]
    [TestCase("Любимый @ahahastya", false, TestName = "user mention")]
    [TestCase("@robot_fan", false, TestName = "username with bot inside")]
    [TestCase("Robot stickers", false, TestName = "word ending in bot")]
    [TestCase("t.me/addstickers/cats", false, TestName = "public link")]
    public void HasBotOrInviteLink_Tests(string title, bool expectedResult)
    {
        Assert.That(SimpleFilters.HasBotOrInviteLink(title), Is.EqualTo(expectedResult), title);
    }

    [TestCase("привет", false, TestName = "NoEmoji")]
    [TestCase("♥️", true, TestName = "heart")]
    [TestCase("🩷", true, TestName = "heart2")]
    [TestCase("💧", true, TestName = "droplet")]
    [TestCase("⁉️", true, TestName = "exclamation_question")]
    [TestCase("Поздравляю! 🔥🔥🔥", false, TestName = "three emoji")]
    [TestCase(
        "✅Получению водительских прав (новые или дубликат);\r\n✅Открытие категории;\r\n✅Миграционка;\r\n✅Регистратура;\r\n✅Патент;\r\n✅Чек;\r\n✅Мед книжка;\r\n✅Мед карта;",
        "true",
        TestName = "lots of emoji"
    )]
    public void Emoji_Tests(string word, bool expectedResult)
    {
        var result = SimpleFilters.TooManyEmojis(word);
        Assert.That(result, Is.EqualTo(expectedResult), string.Join(", ", result));
    }
}
