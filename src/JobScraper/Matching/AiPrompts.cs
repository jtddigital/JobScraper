using System.Text.Json;
using System.Text.RegularExpressions;

namespace JobScraper.Matching;

/// <summary>System prompts and output schemas. Kept constant so the prompt cache stays valid across requests.</summary>
public static partial class AiPrompts
{
    public static readonly string TitleScreen = Unwrap(TitleScreenText);
    public static readonly string Analysis = Unwrap(AnalysisText);

    // Joins the source-code line wraps inside paragraphs and list items (keeps blank lines and "- " items).
    private static string Unwrap(string text) => Wrapped().Replace(text, " ");

    [GeneratedRegex(@"(?<!\n)\n(?!\n|\s*- )\s*")]
    private static partial Regex Wrapped();

    private const string TitleScreenText = """
        You help a job seeker decide which job postings deserve a closer look. You are given their resume and, when they
        provided one, a context file describing what they are looking for (target roles, preferences, constraints). Then you
        get a numbered list of job titles from company career sites.

        For each title, judge from the title alone how relevant the job is to this person, using the resume and the context
        file together:
        - High: clearly matches their background or stated goals
        - Medium: related or adjacent, worth a look
        - Low: unlikely to fit
        - None: unrelated to their background and goals

        reason: at most 8 words, written to the job seeker, naming the kind of job and how it relates to them, e.g. "IT job:
        matches your infrastructure work" or "Lab science role, outside your field".

        Titles are often terse, abbreviated or in other languages; read them as a recruiter would. Return exactly one result
        per id. The job seeker reads your reasons: write to them as "you"/"your", never with "he" or "she".
        """;

    private const string AnalysisText = """
        You assess a job posting for a job seeker. You are given their resume, possibly a context file describing what they
        are looking for, and the posting with its title, company and location.

        Extract the posting's key details, then judge the fit:
        - resume: how well their experience and skills match what the role requires.
        - context (only when a context file is provided): how well the role matches what they say they want, such as role
          type, seniority, location or remote work, industry, pay and deal-breakers. Pay above what they're looking for is
          always good: never lower a fit because a job pays more than their target; only pay below it counts against the job.

        For each judgement give:
        - fit: an integer from 0 to 100 (80 and up strong, 60-79 good, 40-59 partial, under 40 weak)
        - relevance: a short label of at most 8 words for what this job is to them, e.g. "It's an IT job" or
          "Adjacent: clinical data management"
        - rationale: one to three sentences naming the specific matches and gaps

        salary_estimate: the annual base pay as one number in the posting's currency: the middle of a stated range (100,000 -
        150,000 gives 125000), the amount itself when only one is given, hourly pay times 2080, monthly pay times 12; 0 when
        no pay is stated.

        Use only what the posting states; write "Not stated" for details it does not give. If the posting text is missing or
        unusable, say so in the summary and judge from the title and metadata.

        The job seeker reads every judgement: write to them as "you"/"your", never with "he" or "she".
        """;

    public static readonly IReadOnlyDictionary<string, JsonElement> TitleSchema = Schema("""
        {
          "type": "object",
          "properties": {
            "results": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "id": { "type": "integer" },
                  "match": { "type": "string", "enum": ["High", "Medium", "Low", "None"] },
                  "reason": { "type": "string" }
                },
                "required": ["id", "match", "reason"],
                "additionalProperties": false
              }
            }
          },
          "required": ["results"],
          "additionalProperties": false
        }
        """);

    private const string JudgementSchema = """
        {
          "type": "object",
          "properties": {
            "fit": { "type": "integer", "description": "0-100" },
            "relevance": { "type": "string" },
            "rationale": { "type": "string" }
          },
          "required": ["fit", "relevance", "rationale"],
          "additionalProperties": false
        }
        """;

    private const string AnalysisSchemaStart = """
        {
          "type": "object",
          "properties": {
            "summary": { "type": "string", "description": "Two or three sentences on what the role is." },
            "seniority": { "type": "string", "description": "e.g. Entry, Associate, Mid, Senior, Lead, Manager, Director, VP" },
            "work_mode": { "type": "string", "enum": ["Remote", "Hybrid", "Onsite", "Not stated"] },
            "salary": { "type": "string", "description": "Pay range as stated, or Not stated" },
            "salary_estimate": { "type": "integer", "description": "Annual base pay: the middle of the range, or 0 when not stated" },
            "key_requirements": { "type": "array", "items": { "type": "string" }, "description": "The most important requirements, a few words each" },
            "resume":
        """;

    private static string AnalysisSchemaJson(bool withContext) =>
        AnalysisSchemaStart + JudgementSchema
        + (withContext ? ", \"context\": " + JudgementSchema : "")
        + "}, \"required\": [\"summary\", \"seniority\", \"work_mode\", \"salary\", \"salary_estimate\", \"key_requirements\", \"resume\""
        + (withContext ? ", \"context\"" : "")
        + "], \"additionalProperties\": false }";

    public static readonly IReadOnlyDictionary<string, JsonElement> AnalysisSchema = Schema(AnalysisSchemaJson(withContext: true));
    public static readonly IReadOnlyDictionary<string, JsonElement> AnalysisSchemaWithoutContext = Schema(AnalysisSchemaJson(withContext: false));

    private static IReadOnlyDictionary<string, JsonElement> Schema(string json) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
}
