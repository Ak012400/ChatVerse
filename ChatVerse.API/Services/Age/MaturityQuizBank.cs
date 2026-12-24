namespace ChatVerse.API.Services.Age;

// ============================================================
//  MaturityQuizBank — the age "maturity" quiz, now held server-side.
//
//  It used to live only in the frontend (AiQuizPage.tsx) with the
//  correct answers shipped in the JS bundle, and the browser POSTed its
//  own finalScore — so anyone could send {"finalScore":100} and pass the
//  age gate. Now the server picks the questions, keeps the answer key,
//  and grades the submission itself (see AgeController ai-quiz/start
//  and ai-quiz/submit).
//
//  Categories: L = legal, F = financial, C = civic, S = situational,
//  H = health.
// ============================================================

public sealed record MaturityQuestion(string Question, string[] Options, int Correct, string Category);

public static class MaturityQuizBank
{
    public const int QuestionsPerSession = 15;
    public const int SecondsPerQuestion = 10;
    public const int PassPercent = 70;

    public static readonly MaturityQuestion[] Questions =
    {
        new("Minimum age to sign a binding contract in India (without parental consent)?", new[] { "16", "17", "18", "21" }, 2, "L"),
        new("GST stands for:", new[] { "General Sales Tax", "Goods and Services Tax", "Government Service Toll", "Gross State Tax" }, 1, "F"),
        new("A CIBIL score in India typically ranges from:", new[] { "0 to 100", "100 to 500", "300 to 900", "0 to 1000" }, 2, "F"),
        new("Voter ID is issued by which body in India?", new[] { "RBI", "SEBI", "Election Commission", "UIDAI" }, 2, "C"),
        new("If you witness harassment at work, the most appropriate first step is to:", new[] { "Confront the harasser publicly", "Document the incident and report through proper channels", "Ignore it", "Take revenge" }, 1, "S"),
        new("Consent in a relationship can be withdrawn:", new[] { "Only at the start", "Only in writing", "At any time", "Never once given" }, 2, "S"),
        new("A passport in India is issued by:", new[] { "State Government", "Ministry of External Affairs", "RBI", "Income Tax Dept" }, 1, "C"),
        new("EMI primarily reflects:", new[] { "Pure interest", "Pure principal", "Principal + interest", "A government subsidy" }, 2, "F"),
        new("For your annual health check, the most useful baseline test is:", new[] { "MRI of the brain", "Complete blood count + lipid profile", "Bone density scan", "CT angiography" }, 1, "H"),
        new("The IT Act 2000 in India deals with:", new[] { "Income tax", "Cybercrime and e-commerce", "Foreign trade", "Press freedom" }, 1, "L"),
        new("If you find a lost wallet on the street, the right action is:", new[] { "Keep the cash, throw the wallet", "Hand it to nearest police station / try to find owner", "Post it on social media for fame", "Leave it" }, 1, "S"),
        new("In India, the legal driving age for a private car (gear) is:", new[] { "16", "17", "18", "21" }, 2, "L"),
        new("A simple way to verify a news story is to:", new[] { "Trust the first WhatsApp forward", "Check the source on multiple reputable outlets", "Believe screenshots without checking", "Share immediately if it feels right" }, 1, "C"),
        new("If a friend confides they're feeling suicidal, the most responsible action is:", new[] { "Tell them to cheer up", "Listen without judgement and help them reach a professional / helpline", "Promise total secrecy with no follow-up", "Avoid the conversation" }, 1, "H"),
        new("A reasonable monthly emergency fund target is:", new[] { "No need for one", "1 day of expenses", "3-6 months of expenses", "10 years of expenses" }, 2, "F"),
        new("Aadhaar is issued by:", new[] { "NPCI", "UIDAI", "TRAI", "SEBI" }, 1, "C"),
        new("A police FIR can normally be filed at:", new[] { "Any local court", "The nearest police station", "The RBI", "A municipal office" }, 1, "L"),
        new("Adults living together typically split shared expenses by:", new[] { "Whoever earns less pays nothing", "Mutual agreement based on incomes / fairness", "Always 50/50 regardless of income", "One person silently absorbs all costs" }, 1, "S"),
        new("A safe annual sun-exposure habit includes:", new[] { "No sunscreen ever", "Sunscreen + limiting peak hours", "Tanning beds daily", "Avoiding outdoors entirely" }, 1, "H"),
        new("When buying property in India, the most important document to verify is:", new[] { "Title deed and encumbrance certificate", "A photo of the building", "The owner's favourite colour", "WhatsApp chat with broker" }, 0, "L"),
    };
}

/// <summary>One served question: which bank entry, the option order shown,
/// and the correct index IN THAT ORDER (never sent to the client).</summary>
public sealed record MaturityQuizItem(int BankIndex, int[] OptionOrder, int Correct);

/// <summary>Server-side quiz session, kept in Redis until submitted.</summary>
public sealed record MaturityQuizSession(string UserId, long StartedAtUnix, List<MaturityQuizItem> Items);
