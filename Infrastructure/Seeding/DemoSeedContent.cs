using MIO.Core.Enums;

namespace MIO.Infrastructure.Seeding;

// Arabic demo content for the local demo database (see DemoDataSeeder).
// Every problem's answer and every graded solution below was checked by hand;
// scores match the feedback given for each solution variant.

internal sealed record SeedUser(
    string Key, string First, string Middle, string Last, string UserName,
    string Phone, Gender Gender, string? Bio, int CreatedDaysAgo)
{
    public string Email => $"{UserName}@pmo-demo.ps";
}

internal sealed record SeedTrainer(SeedUser User, string Specialization, bool Accepted);

internal sealed record SeedStudent(
    SeedUser User, string GradeLevel, string City, string School, string NationalId, bool Accepted, int JoinYear);

internal sealed record SeedGroup(
    string Key, string Name, string Description, string TrainerKey, int StartDaysAgo, string[] StudentKeys);

/// <summary>A solution a student can submit. Score/Feedback are used only once the contest has ended.</summary>
internal sealed record SeedVariant(string Text, int Score, string Feedback);

internal sealed record SeedExample(string Input, string Output, string? Explanation);

/// <summary>
/// Variants: [0] full solution, [1] full solution written differently (minor issue),
/// [2] partial solution, [3] weak attempt. Bank problems carry their model solution(s) instead.
/// </summary>
internal sealed record SeedProblem(
    string Key, string Title, string Topic, Difficulty Difficulty, string Statement, string? Constraints,
    SeedExample[] Examples, string TrainerKey, SeedVariant[] Variants, bool Published = true);

internal sealed record SeedContest(
    string Key, string Title, string Description, string GroupKey, Difficulty Difficulty,
    int StartDayOffset, int StartHourUtc, int EndDayOffset, int EndHourUtc, string[] ProblemKeys);

internal sealed record SeedBankSubmission(string ProblemKey, string StudentKey, int VariantIndex, bool Published, int DaysAgo);

internal sealed record SeedComment(string Key, string ProblemKey, string AuthorKey, string? ParentKey, string Body, int DaysAgo);

internal static class DemoSeedContent
{
    public const string DemoPassword = "waed1234";

    // ───────────────────────────── Users ─────────────────────────────

    public static readonly SeedUser[] Admins =
    [
        new("a1", "لينا", "مروان", "قاسم", "lina.qasem", "+970599100001", Gender.Female,
            "منسّقة أولمبياد فلسطين للرياضيات، تتابع تسجيل المدربين والطلاب وتنظيم المجموعات التدريبية.", 120),
        new("a2", "عماد", "فؤاد", "الريماوي", "imad.rimawi", "+970599100002", Gender.Male,
            "مسؤول النظام التقني في منصة الأولمبياد، يدير حسابات المستخدمين وصلاحياتهم ويتابع جاهزية المنصة قبل كل مسابقة.", 118),
    ];

    public static readonly SeedTrainer[] Trainers =
    [
        new(new("t1", "سامر", "خليل", "الحسيني", "samer.husseini", "+970599100011", Gender.Male,
            "دكتوراه في الرياضيات البحتة، درّب فرق فلسطين في الأولمبياد العربي للرياضيات، ويركّز على الجبر والمتباينات.", 110),
            "الجبر والمتباينات", true),
    ];

    private static SeedStudent S(string key, string first, string middle, string last, string user, int n, Gender g,
        string grade, string city, string school, int joinYear, bool accepted = true, int createdDaysAgo = 95) =>
        new(new(key, first, middle, last, user, $"+9705692002{n:00}", g, null, createdDaysAgo),
            grade, city, school, $"4{n:00}7315{(n * 37) % 100:00}", accepted, joinYear);

    private const string G9 = "الصف التاسع";
    private const string G10 = "الصف العاشر";
    private const string G11 = "الصف الحادي عشر";

    public static readonly SeedStudent[] Students =
    [
        S("s01", "يوسف", "أحمد", "الخطيب", "yousef.khatib", 1, Gender.Male, G11, "رام الله", "مدرسة ذكور رام الله الثانوية", 2024),
        S("s02", "لين", "محمد", "عوض", "leen.awad", 2, Gender.Female, G11, "رام الله", "مدرسة بنات رام الله الثانوية", 2024),
        S("s03", "عمر", "خالد", "الشريف", "omar.sharif", 3, Gender.Male, G10, "البيرة", "مدرسة البيرة الثانوية للبنين", 2025),
        S("s04", "سلمى", "رامي", "حداد", "salma.haddad", 4, Gender.Female, G10, "رام الله", "مدرسة بنات رام الله الثانوية", 2025),
        S("s05", "كريم", "نادر", "عبد الهادي", "kareem.abdulhadi", 5, Gender.Male, G11, "البيرة", "مدرسة البيرة الثانوية للبنين", 2024),
    ];

    // ───────────────────────────── Groups ─────────────────────────────
    // Student order = strongest first; contest results are derived from it.

    public static readonly SeedGroup[] Groups =
    [
        new("g1", "نخبة الجبر — رام الله",
            "مجموعة تدريبية لطلاب الصفين العاشر والحادي عشر في رام الله والبيرة، تركّز على المعادلات وعلاقات فييتا والمعادلات الدالية والمتباينات الكلاسيكية استعدادًا للتصفيات الوطنية.",
            "t1", 75, ["s01", "s02", "s05", "s03", "s04"]),
    ];

    // ───────────────────────────── Contests ─────────────────────────────

    public static readonly SeedContest[] Contests =
    [
        new("c1", "مسابقة الجبر التمهيدية",
            "مسابقة من ثلاث مسائل في علاقات فييتا والأنظمة المتماثلة والمعادلات الدالية، مدتها ثلاث ساعات.",
            "g1", Difficulty.Medium, -40, 7, -40, 10, ["p1_1", "p1_2", "p1_3"]),
        new("c5", "تحدّي المتباينات الأسبوعي",
            "تحدٍّ مفتوح لمدة ستة أيام في متباينة الوسطين الحسابي والهندسي وتطبيقاتها. يُصحَّح بعد انتهاء التحدي.",
            "g1", Difficulty.Hard, -2, 7, 4, 19, ["p5_1", "p5_2", "p5_3"]),
    ];

    // ───────────────────────────── Contest problems ─────────────────────────────

    public static readonly SeedProblem[] ContestProblems =
    [
        new("p1_1", "مجموع مربعَي جذرَي معادلة تربيعية", "الجبر", Difficulty.Easy,
            "إذا كان a و b جذرَي المعادلة x² − 7x + 3 = 0، فأوجد قيمة a² + b² دون حساب الجذرين.",
            "a و b عددان حقيقيان (مميّز المعادلة 49 − 12 = 37 > 0).",
            [new("x² − 5x + 6 = 0", "a² + b² = 13", "الجذران 2 و 3، و 4 + 9 = 13. وباستخدام فييتا: 5² − 2·6 = 13.")],
            "t1",
            [
                new("من علاقات فييتا للمعادلة x² − 7x + 3 = 0:\na + b = 7 و ab = 3.\nنستخدم المتطابقة a² + b² = (a + b)² − 2ab:\na² + b² = 7² − 2·3 = 49 − 6 = 43.\nالجواب: 43.",
                    100, "حل كامل ومختصر، واستخدام صحيح لعلاقات فييتا والمتطابقة. أحسنت."),
                new("مجموع الجذرين = −(−7)/1 = 7، وحاصل ضربهما = 3/1 = 3.\n(a + b)² = a² + 2ab + b² ⇒ 49 = a² + b² + 6 ⇒ a² + b² = 43.",
                    95, "الحل صحيح والجواب 43. كان يُفضَّل ذكر أن المميز موجب لتبرير وجود جذرين حقيقيين."),
                new("حسب فييتا: a + b = 7 و ab = 3.\na² + b² = (a + b)² − ab = 49 − 3 = 46.",
                    50, "استخدمت علاقات فييتا بشكل صحيح، لكن المتطابقة الصحيحة هي (a + b)² − 2ab لا (a + b)² − ab. الجواب الصحيح 43."),
                new("باستخدام القانون العام: x = (7 ± √37)/2.\nإذن a² + b² = (7² + 37)/2 = 49.",
                    15, "فكرة استخدام القانون العام مقبولة، لكن التربيع خاطئ: a² + b² = ((7+√37)² + (7−√37)²)/4 = (2·49 + 2·37)/4 = 43. راجع فك مربع مجموع حدّين."),
            ]),
        new("p1_2", "نظام معادلات متماثل", "المعادلات والمتباينات", Difficulty.Medium,
            "أوجد جميع الأزواج الحقيقية (x, y) التي تحقق النظام:\nx + y = 5\nx³ + y³ = 35",
            "x و y عددان حقيقيان.",
            [],
            "t1",
            [
                new("نستخدم المتطابقة x³ + y³ = (x + y)³ − 3xy(x + y).\n35 = 125 − 15xy ⇒ 15xy = 90 ⇒ xy = 6.\nإذن x و y جذرا المعادلة t² − 5t + 6 = 0، أي (t − 2)(t − 3) = 0، فالجذران 2 و 3.\nالحلول: (x, y) = (2, 3) أو (3, 2).\nتحقق: 2 + 3 = 5 و 8 + 27 = 35.",
                    100, "حل نموذجي: متطابقة مناسبة، ثم معادلة الجذرين، ثم ذكر الزوجين مع التحقق."),
                new("x³ + y³ = (x + y)(x² − xy + y²) ⇒ 35 = 5(x² − xy + y²) ⇒ x² − xy + y² = 7.\nوبما أن x² + y² = 25 − 2xy فإن 25 − 3xy = 7 ⇒ xy = 6.\nبالتعويض y = 5 − x: x(5 − x) = 6 ⇒ x² − 5x + 6 = 0 ⇒ x = 2 أو x = 3.\nالحلول: (2, 3) و (3, 2).",
                    95, "طريقة مختلفة وصحيحة. ينقصك سطر تحقق أخير، لكن الحل مكتمل."),
                new("x³ + y³ = (x + y)³ − 3xy(x + y) ⇒ 35 = 125 − 15xy ⇒ xy = 6.\nعددان مجموعهما 5 وحاصل ضربهما 6 هما 2 و 3، إذن الحل (2, 3).",
                    70, "الوصول إلى xy = 6 صحيح، لكنك نسيت الحل المتماثل (3, 2)، والمسألة تطلب جميع الأزواج المرتبة."),
                new("بالتجربة: x = 2 و y = 3 تحقق المعادلتين لأن 2 + 3 = 5 و 8 + 27 = 35.",
                    30, "الزوج صحيح، لكن التجربة لا تثبت عدم وجود حلول أخرى، وفاتك الزوج (3, 2). استخدم متطابقة مجموع المكعبين."),
            ]),
        new("p1_3", "معادلة دالية خطية", "الدوال", Difficulty.Hard,
            "الدالة f: ℝ → ℝ تحقق f(x) + 2f(1 − x) = 3x لكل عدد حقيقي x.\nأوجد صيغة f(x)، ثم احسب f(0).",
            "يجب إثبات أن الصيغة التي تجدها هي الوحيدة الممكنة.",
            [],
            "t1",
            [
                new("بتعويض x بـ 1 − x نحصل على: f(1 − x) + 2f(x) = 3(1 − x).\nلنضع A = f(x) و B = f(1 − x):\nA + 2B = 3x ... (1)\n2A + B = 3 − 3x ... (2)\nنضرب (2) في 2 ونطرح (1): 3A = 6 − 6x − 3x = 6 − 9x ⇒ A = 2 − 3x.\nإذن f(x) = 2 − 3x، وهي الصيغة الوحيدة لأنها نتجت بالضرورة من المعادلة.\nتحقق: (2 − 3x) + 2(2 − 3(1 − x)) = 2 − 3x + 2(−1 + 3x) = 3x ✓.\nf(0) = 2.",
                    100, "ممتاز: تعويض ذكي، حل نظام خطي، ثم تحقق من الصيغة. هذا هو الحل المتوقع."),
                new("نعوّض x → 1 − x فنحصل على 2f(x) + f(1 − x) = 3 − 3x.\nمن المعادلة الأصلية: f(1 − x) = (3x − f(x))/2.\nبالتعويض: 2f(x) + (3x − f(x))/2 = 3 − 3x ⇒ 4f(x) + 3x − f(x) = 6 − 6x ⇒ 3f(x) = 6 − 9x.\nإذن f(x) = 2 − 3x و f(0) = 2.",
                    95, "حل صحيح بالحذف بالتعويض. أضف دائمًا خطوة التحقق من أن الدالة تحقق المعادلة الأصلية."),
                new("نضع x = 0: f(0) + 2f(1) = 0.\nنضع x = 1: f(1) + 2f(0) = 3.\nمن الأولى f(0) = −2f(1)، وبالتعويض: f(1) − 4f(1) = 3 ⇒ f(1) = −1، إذن f(0) = 2.",
                    50, "حساب f(0) = 2 صحيح، لكن المطلوب أيضًا صيغة f(x) العامة. الفكرة نفسها تنجح إذا عوّضت x و 1 − x بدل قيمتين محددتين."),
                new("نفرض f(x) = 1 − x، فيكون f(1 − x) = x.\nإذن f(x) + 2f(1 − x) = 1 − x + 2x = 1 + x.\nالجواب f(x) = 1 − x و f(0) = 1.",
                    10, "التحقق نفسه يبيّن أن 1 + x ≠ 3x، فالدالة المفترضة لا تحقق المعادلة. لا تفترض شكل الدالة؛ عوّض x بـ 1 − x وحل النظام."),
            ]),
        new("p5_1", "متباينة الوسطين لعددين", "المتباينات", Difficulty.Easy,
            "أثبت أنه لكل عددين حقيقيين موجبين a و b:\n(a + b)/2 ≥ √(ab)\nومتى تتحقق المساواة؟",
            "a > 0 و b > 0.",
            [new("a = 4, b = 9", "6.5 ≥ 6", "الوسط الحسابي 13/2 = 6.5 والوسط الهندسي √36 = 6.")],
            "t1",
            [
                new("بما أن a و b موجبان فإن √a و √b معرّفان.\n(√a − √b)² ≥ 0 ⇒ a − 2√(ab) + b ≥ 0 ⇒ (a + b)/2 ≥ √(ab).\nتتحقق المساواة إذا وفقط إذا √a = √b، أي a = b.", 0, ""),
                new("المتباينة تكافئ a + b ≥ 2√(ab).\nبتربيع الطرفين الموجبين: (a + b)² ≥ 4ab ⇔ a² − 2ab + b² ≥ 0 ⇔ (a − b)² ≥ 0، وهذا صحيح دائمًا.\nالمساواة عند a = b.", 0, ""),
                new("نجرّب a = 1, b = 4: (1 + 4)/2 = 2.5 ≥ √4 = 2، و a = b = 3: 3 ≥ 3. إذن المتباينة صحيحة والمساواة عند a = b.", 0, ""),
                new("(a + b)/2 ≥ √(ab) لأن الجمع دائمًا أكبر من الضرب.", 0, ""),
            ]),
        new("p5_2", "أصغر قيمة للمقدار x + 9/x", "المتباينات", Difficulty.Medium,
            "أوجد أصغر قيمة للمقدار x + 9/x حيث x عدد حقيقي موجب، وحدّد قيمة x التي تحققها.",
            "x > 0.",
            [],
            "t1",
            [
                new("حسب متباينة الوسطين للعددين الموجبين x و 9/x:\nx + 9/x ≥ 2√(x · 9/x) = 2√9 = 6.\nتتحقق المساواة عندما x = 9/x، أي x² = 9، و x = 3 (لأن x > 0).\nأصغر قيمة 6 عند x = 3.", 0, ""),
                new("x + 9/x − 6 = (x² − 6x + 9)/x = (x − 3)²/x ≥ 0 لأن x > 0.\nإذن x + 9/x ≥ 6، والمساواة عند x = 3. أصغر قيمة 6.", 0, ""),
                new("عند x = 3 يكون المقدار 3 + 3 = 6، وعند x = 1 يكون 10، وعند x = 9 يكون 10. إذن أصغر قيمة 6.", 0, ""),
                new("أصغر قيمة عندما x أصغر ما يمكن، وعند x = 1 تكون القيمة 10.", 0, ""),
            ]),
        new("p5_3", "متباينة بشرط حاصل الضرب", "المتباينات", Difficulty.Hard,
            "لتكن a و b و c أعدادًا حقيقية موجبة حيث abc = 1. أثبت أن:\na² + b² + c² ≥ a + b + c",
            "a, b, c > 0 و abc = 1.",
            [],
            "t1",
            [
                new("من متباينة الوسطين: a + b + c ≥ 3∛(abc) = 3.\nومن متباينة الوسط التربيعي والحسابي (أو كوشي): a² + b² + c² ≥ (a + b + c)²/3.\nإذن a² + b² + c² ≥ (a + b + c) · (a + b + c)/3 ≥ (a + b + c) · 1.\nالمساواة عند a = b = c = 1. ∎", 0, ""),
                new("لكل عدد موجب t: t² − t ≥ t − 1 ⇔ (t − 1)² ≥ 0.\nبالجمع: a² + b² + c² − (a + b + c) ≥ (a + b + c) − 3 ≥ 0،\nلأن a + b + c ≥ 3∛(abc) = 3. ∎", 0, ""),
                new("نفرض a = b = c = 1، فيكون الطرفان 3 = 3. وإذا كبر أحد الأعداد كبر مربعه أسرع، إذن المتباينة صحيحة.", 0, ""),
                new("a² ≥ a لكل عدد موجب، وبالجمع نحصل على المطلوب.", 0, ""),
            ]),
    ];

    // ───────────────────────────── Problem bank ─────────────────────────────
    // Variants hold the model solution(s) students publish to the bank.

    public static readonly SeedProblem[] BankProblems =
    [
        new("b01", "مجموع الأعداد الفردية", "المتتاليات", Difficulty.Easy,
            "أوجد مجموع الأعداد الفردية من 1 إلى 99.", null,
            [new("1 + 3 + 5 + 7", "16", "مجموع أول 4 أعداد فردية = 4² = 16.")], "t1",
            [
                new("الأعداد الفردية من 1 إلى 99 متتالية حسابية حدها الأول 1 وأساسها 2.\nعدد حدودها: (99 − 1)/2 + 1 = 50.\nالمجموع = 50 · (1 + 99)/2 = 50 · 50 = 2500.", 0, ""),
                new("مجموع أول n عدد فردي يساوي n²، لأن 1 + 3 + … + (2n − 1) = n(1 + 2n − 1)/2 = n².\nالعدد 99 هو العدد الفردي رقم 50، إذن المجموع 50² = 2500.", 0, ""),
                new("نجمع الحدود أزواجًا من الطرفين: 1 + 99 = 100، 3 + 97 = 100، …، 49 + 51 = 100.\nعدد الحدود 50، فعدد الأزواج 25.\nالمجموع = 25 · 100 = 2500.", 0, ""),
            ]),
        new("b02", "متتالية هندسية من حدّين", "المتتاليات", Difficulty.Easy,
            "متتالية هندسية حدها الثالث 12 وحدها السادس 96. أوجد أساسها وحدها الأول ومجموع حدودها الخمسة الأولى.", null,
            [], "t1",
            [
                new("a₃ = a₁r² = 12 و a₆ = a₁r⁵ = 96.\nبالقسمة: r³ = 8 ⇒ r = 2، ثم a₁ = 12/4 = 3.\nS₅ = a₁(r⁵ − 1)/(r − 1) = 3 · 31 = 93.", 0, ""),
                new("a₆ / a₃ = r³ = 96 / 12 = 8، إذن r = 2.\na₁ = a₃ / r² = 12 / 4 = 3.\nالحدود الخمسة الأولى: 3، 6، 12، 24، 48، ومجموعها 93.", 0, ""),
            ]),
        new("b11", "متباينة المقلوبات", "المتباينات", Difficulty.Hard,
            "لتكن a و b و c أعدادًا حقيقية موجبة حيث a + b + c = 3. أثبت أن:\n1/a + 1/b + 1/c ≥ 3", null, [], "t1",
            [
                new("حسب متباينة الوسطين الحسابي والتوافقي (أو كوشي):\n(a + b + c)(1/a + 1/b + 1/c) ≥ 9.\nبما أن a + b + c = 3 فإن 1/a + 1/b + 1/c ≥ 3، والمساواة عند a = b = c = 1. ∎", 0, ""),
                new("لكل x > 0: x + 1/x ≥ 2 حسب متباينة الوسطين، أي 1/x ≥ 2 − x.\nبتطبيقها على a و b و c والجمع: 1/a + 1/b + 1/c ≥ 6 − (a + b + c) = 6 − 3 = 3.\nالمساواة عندما a = b = c = 1. ∎", 0, ""),
            ]),
        new("b12", "معادلة كوشي على الأعداد الصحيحة", "الدوال", Difficulty.Hard,
            "أوجد جميع الدوال f: ℤ → ℤ التي تحقق f(m + n) = f(m) + f(n) لكل عددين صحيحين m و n.", null, [], "t1",
            [
                new("بوضع m = n = 0: f(0) = 2f(0) ⇒ f(0) = 0.\nلنضع c = f(1). بالاستقراء: f(n + 1) = f(n) + c، إذن f(n) = cn لكل n ≥ 0.\nبوضع m = −n: f(0) = f(n) + f(−n) ⇒ f(−n) = −cn.\nإذن f(n) = cn لكل n ∈ ℤ، حيث c عدد صحيح، وهذه الدوال تحقق المعادلة فعلًا. ∎", 0, ""),
                new("f(0) = f(0 + 0) = 2f(0)، إذن f(0) = 0.\nلكل عدد صحيح موجب n: f(n) = f(1 + 1 + … + 1) = n · f(1) بتطبيق المعادلة n − 1 مرة.\nومن f(n) + f(−n) = f(0) = 0 نجد f(−n) = −n · f(1).\nإذن f(n) = cn حيث c = f(1) ∈ ℤ، وكل دالة من هذا الشكل تحقق المعادلة. ∎", 0, ""),
            ]),
    ];

    public static readonly SeedBankSubmission[] BankSubmissions =
    [
        new("b01", "s03", 0, true, 30), new("b01", "s04", 1, true, 25),
        new("b02", "s02", 0, true, 20), new("b02", "s05", 0, false, 12),
        new("b11", "s05", 0, true, 4),
        new("b12", "s01", 0, true, 3),
    ];

    // ───────────────────────────── Discussions (bank problems) ─────────────────────────────

    public static readonly SeedComment[] Comments =
    [
        new("m14", "b12", "s02", null,
            "هل تبقى النتيجة صحيحة لو كان المجال الأعداد النسبية ℚ؟", 3),
        new("m15", "b12", "t1", "m14",
            "نعم، على ℚ تكون الحلول أيضًا f(x) = cx، ويثبت ذلك بحساب f(1/q) من f(1) = q · f(1/q). أما على ℝ فنحتاج شرطًا إضافيًا كالاتصال.", 2),
    ];
}
