#nullable disable
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ScreenTranslator
{
    /// <summary>Translations of one word that share a word type, e.g. "noun": house, home, dwelling.</summary>
    public sealed class DictionaryGroup
    {
        public string PartOfSpeech = "";
        public List<string> Terms = new List<string>();
    }

    public sealed class DictionaryResult
    {
        public string Translation = "";
        public string DetectedSource = "";
        public List<DictionaryGroup> Groups = new List<DictionaryGroup>();
        public List<string> Definitions = new List<string>();
        public string Example = "";

        public bool IsEmpty => string.IsNullOrWhiteSpace(Translation) && Groups.Count == 0;
    }

    /// <summary>
    /// Looks a single word up the way a dictionary would: the main translation, the other translations grouped by
    /// word type, a definition and an example when the service has them. It uses the same public Google Translate
    /// web endpoint as the translation library, so it needs no key.
    /// </summary>
    public sealed class DictionaryService
    {
        private static readonly HttpClient Http = CreateClient();

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36");
            return client;
        }

        /// <param name="sourceLang">A language code, or null/"auto" to detect it.</param>
        public async Task<DictionaryResult> LookupAsync(string word, string sourceLang, string targetLang, CancellationToken ct)
        {
            string source = string.IsNullOrEmpty(sourceLang) ? "auto" : sourceLang;

            string url = "https://translate.googleapis.com/translate_a/single?client=gtx"
                         + "&sl=" + Uri.EscapeDataString(source)
                         + "&tl=" + Uri.EscapeDataString(targetLang)
                         + "&dt=t&dt=bd&dt=md&dt=ex"
                         + "&q=" + Uri.EscapeDataString(word);

            using (HttpResponseMessage response = await Http.GetAsync(url, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                return Parse(json);
            }
        }

        private static DictionaryResult Parse(string json)
        {
            var result = new DictionaryResult();

            using (JsonDocument document = JsonDocument.Parse(json))
            {
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Array)
                    return result;

                // [0] translated segments, each [translated, original, ...]
                if (TryGet(root, 0, out JsonElement segments) && segments.ValueKind == JsonValueKind.Array)
                {
                    var text = new StringBuilder();
                    foreach (JsonElement segment in segments.EnumerateArray())
                    {
                        if (TryGet(segment, 0, out JsonElement part) && part.ValueKind == JsonValueKind.String)
                            text.Append(part.GetString());
                    }
                    result.Translation = text.ToString().Trim();
                }

                // [1] dictionary entries by word type: [type, [terms...], [[term, [back translations]...]...], ...]
                if (TryGet(root, 1, out JsonElement entries) && entries.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement entry in entries.EnumerateArray())
                    {
                        var group = new DictionaryGroup();

                        if (TryGet(entry, 0, out JsonElement type) && type.ValueKind == JsonValueKind.String)
                            group.PartOfSpeech = type.GetString();

                        if (TryGet(entry, 1, out JsonElement terms) && terms.ValueKind == JsonValueKind.Array)
                        {
                            foreach (JsonElement term in terms.EnumerateArray())
                            {
                                if (term.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(term.GetString()))
                                    group.Terms.Add(term.GetString());
                            }
                        }

                        if (group.Terms.Count > 0)
                            result.Groups.Add(group);
                    }
                }

                // [2] detected source language
                if (TryGet(root, 2, out JsonElement language) && language.ValueKind == JsonValueKind.String)
                    result.DetectedSource = language.GetString();

                // [12] definitions in the source language: [[type, [[definition, id, example], ...], word], ...]
                if (TryGet(root, 12, out JsonElement definitions) && definitions.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement group in definitions.EnumerateArray())
                    {
                        if (!TryGet(group, 1, out JsonElement items) || items.ValueKind != JsonValueKind.Array)
                            continue;

                        foreach (JsonElement item in items.EnumerateArray())
                        {
                            if (result.Definitions.Count >= 4)
                                break;

                            if (TryGet(item, 0, out JsonElement definition) && definition.ValueKind == JsonValueKind.String)
                                result.Definitions.Add(definition.GetString());
                        }
                    }
                }

                // [13] usage examples: [[[ "sentence with <b>word</b>", ...], ...]]
                if (TryGet(root, 13, out JsonElement examples)
                    && TryGet(examples, 0, out JsonElement exampleList)
                    && TryGet(exampleList, 0, out JsonElement firstExample)
                    && TryGet(firstExample, 0, out JsonElement exampleText)
                    && exampleText.ValueKind == JsonValueKind.String)
                {
                    result.Example = WebUtility.HtmlDecode(Regex.Replace(exampleText.GetString(), "<.*?>", ""));
                }
            }

            return result;
        }

        private static bool TryGet(JsonElement element, int index, out JsonElement child)
        {
            child = default;

            if (element.ValueKind != JsonValueKind.Array || index >= element.GetArrayLength())
                return false;

            child = element[index];
            return child.ValueKind != JsonValueKind.Null;
        }
    }
}
