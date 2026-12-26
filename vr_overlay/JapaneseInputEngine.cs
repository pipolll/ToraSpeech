using System.Text;

namespace ToraSpeechOverlay;

public sealed class JapaneseInputEngine
{
    public const int DefaultMaxLength = 144;

    private static readonly Dictionary<char, char> DakutenMap = new()
    {
        // Hiragana
        ['か'] = 'が', ['き'] = 'ぎ', ['く'] = 'ぐ', ['け'] = 'げ', ['こ'] = 'ご',
        ['さ'] = 'ざ', ['し'] = 'じ', ['す'] = 'ず', ['せ'] = 'ぜ', ['そ'] = 'ぞ',
        ['た'] = 'だ', ['ち'] = 'ぢ', ['つ'] = 'づ', ['て'] = 'で', ['と'] = 'ど',
        ['は'] = 'ば', ['ひ'] = 'び', ['ふ'] = 'ぶ', ['へ'] = 'べ', ['ほ'] = 'ぼ',
        ['ぱ'] = 'ば', ['ぴ'] = 'び', ['ぷ'] = 'ぶ', ['ぺ'] = 'べ', ['ぽ'] = 'ぼ',
        ['う'] = 'ゔ',
        // Toggle back when already voiced
        ['が'] = 'か', ['ぎ'] = 'き', ['ぐ'] = 'く', ['げ'] = 'け', ['ご'] = 'こ',
        ['ざ'] = 'さ', ['じ'] = 'し', ['ず'] = 'す', ['ぜ'] = 'せ', ['ぞ'] = 'そ',
        ['だ'] = 'た', ['ぢ'] = 'ち', ['づ'] = 'つ', ['で'] = 'て', ['ど'] = 'と',
        ['ば'] = 'は', ['び'] = 'ひ', ['ぶ'] = 'ふ', ['べ'] = 'へ', ['ぼ'] = 'ほ',
        ['ゔ'] = 'う',

        // Katakana
        ['カ'] = 'ガ', ['キ'] = 'ギ', ['ク'] = 'グ', ['ケ'] = 'ゲ', ['コ'] = 'ゴ',
        ['サ'] = 'ザ', ['シ'] = 'ジ', ['ス'] = 'ズ', ['セ'] = 'ゼ', ['ソ'] = 'ゾ',
        ['タ'] = 'ダ', ['チ'] = 'ヂ', ['ツ'] = 'ヅ', ['テ'] = 'デ', ['ト'] = 'ド',
        ['ハ'] = 'バ', ['ヒ'] = 'ビ', ['フ'] = 'ブ', ['ヘ'] = 'ベ', ['ホ'] = 'ボ',
        ['パ'] = 'バ', ['ピ'] = 'ビ', ['プ'] = 'ブ', ['ペ'] = 'ベ', ['ポ'] = 'ボ',
        ['ウ'] = 'ヴ',
        ['ガ'] = 'カ', ['ギ'] = 'キ', ['グ'] = 'ク', ['ゲ'] = 'ケ', ['ゴ'] = 'コ',
        ['ザ'] = 'サ', ['ジ'] = 'シ', ['ズ'] = 'ス', ['ゼ'] = 'セ', ['ゾ'] = 'ソ',
        ['ダ'] = 'タ', ['ヂ'] = 'チ', ['ヅ'] = 'ツ', ['デ'] = 'テ', ['ド'] = 'ト',
        ['バ'] = 'ハ', ['ビ'] = 'ヒ', ['ブ'] = 'フ', ['ベ'] = 'ヘ', ['ボ'] = 'ホ',
        ['ヴ'] = 'ウ',
    };

    private static readonly Dictionary<char, char> HandakutenMap = new()
    {
        ['は'] = 'ぱ', ['ひ'] = 'ぴ', ['ふ'] = 'ぷ', ['へ'] = 'ぺ', ['ほ'] = 'ぽ',
        ['ば'] = 'ぱ', ['び'] = 'ぴ', ['ぶ'] = 'ぷ', ['べ'] = 'ぺ', ['ぼ'] = 'ぽ',
        ['ぱ'] = 'は', ['ぴ'] = 'ひ', ['ぷ'] = 'ふ', ['ぺ'] = 'へ', ['ぽ'] = 'ほ',

        ['ハ'] = 'パ', ['ヒ'] = 'ピ', ['フ'] = 'プ', ['ヘ'] = 'ペ', ['ホ'] = 'ポ',
        ['バ'] = 'パ', ['ビ'] = 'ピ', ['ブ'] = 'プ', ['ベ'] = 'ペ', ['ボ'] = 'ポ',
        ['パ'] = 'ハ', ['ピ'] = 'ヒ', ['プ'] = 'フ', ['ペ'] = 'ヘ', ['ポ'] = 'ホ',
    };

    private static readonly Dictionary<char, char> SmallKanaMap = new()
    {
        ['あ'] = 'ぁ', ['い'] = 'ぃ', ['う'] = 'ぅ', ['え'] = 'ぇ', ['お'] = 'ぉ',
        ['や'] = 'ゃ', ['ゆ'] = 'ゅ', ['よ'] = 'ょ', ['つ'] = 'っ', ['わ'] = 'ゎ',
        ['ぁ'] = 'あ', ['ぃ'] = 'い', ['ぅ'] = 'う', ['ぇ'] = 'え', ['ぉ'] = 'お',
        ['ゃ'] = 'や', ['ゅ'] = 'ゆ', ['ょ'] = 'よ', ['っ'] = 'つ', ['ゎ'] = 'わ',

        ['ア'] = 'ァ', ['イ'] = 'ィ', ['ウ'] = 'ゥ', ['エ'] = 'ェ', ['オ'] = 'ォ',
        ['ヤ'] = 'ャ', ['ユ'] = 'ュ', ['ヨ'] = 'ョ', ['ツ'] = 'ッ', ['ワ'] = 'ヮ',
        ['ァ'] = 'ア', ['ィ'] = 'イ', ['ゥ'] = 'ウ', ['ェ'] = 'エ', ['ォ'] = 'オ',
        ['ャ'] = 'ヤ', ['ュ'] = 'ユ', ['ョ'] = 'ヨ', ['ッ'] = 'ツ', ['ヮ'] = 'ワ',
    };

    private static readonly Dictionary<string, string> RomajiTable = BuildRomajiTable();
    private static readonly HashSet<string> RomajiPrefixes = BuildRomajiPrefixes(RomajiTable);

    private readonly StringBuilder _committed = new();
    private string _pendingRomaji = string.Empty;

    public int MaxLength { get; set; } = DefaultMaxLength;
    public bool RomajiKatakanaMode { get; set; }

    public string CommittedText => _committed.ToString();
    public string PendingRomaji => _pendingRomaji;
    public string DisplayText => _committed.ToString() + _pendingRomaji;
    public int TotalLength => _committed.Length + _pendingRomaji.Length;
    public bool HasContent => _committed.Length > 0 || _pendingRomaji.Length > 0;

    public void AppendLiteral(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        FlushPendingRomaji();
        AppendCommitted(text);
    }

    public void InputRomajiChar(char rawChar)
    {
        char ch = char.ToLowerInvariant(rawChar);
        if (ch is < 'a' or > 'z')
        {
            if (ch == '\'' && _pendingRomaji == "n")
            {
                _pendingRomaji = string.Empty;
                AppendCommitted(FormatKana("ん"));
                return;
            }
            FlushPendingRomaji();
            AppendCommitted(rawChar.ToString());
            return;
        }

        string buffer = _pendingRomaji + ch;
        _pendingRomaji = string.Empty;

        while (buffer.Length > 0)
        {
            // "nn" -> ん
            if (buffer.Length >= 2 && buffer[0] == 'n' && buffer[1] == 'n')
            {
                AppendCommitted(FormatKana("ん"));
                buffer = buffer[2..];
                continue;
            }

            // Single 'n' followed by non-vowel / non-y / non-n -> ん + remainder
            if (buffer.Length >= 2 && buffer[0] == 'n' && !IsVowelOrY(buffer[1]) && buffer[1] != 'n')
            {
                AppendCommitted(FormatKana("ん"));
                buffer = buffer[1..];
                continue;
            }

            // Double consonant (sokuon: kk, tt, pp, ss, etc., excluding vowels and 'n')
            if (buffer.Length >= 2 &&
                buffer[0] == buffer[1] &&
                !IsVowel(buffer[0]) &&
                buffer[0] != 'n')
            {
                AppendCommitted(FormatKana("っ"));
                buffer = buffer[1..];
                continue;
            }

            // Exact match in romaji table
            if (RomajiTable.TryGetValue(buffer, out string? kana))
            {
                AppendCommitted(FormatKana(kana));
                buffer = string.Empty;
                break;
            }

            // Still a valid prefix -> keep as pending
            if (RomajiPrefixes.Contains(buffer))
            {
                _pendingRomaji = buffer;
                break;
            }

            // No longer a valid prefix: commit first char (convert 'n' -> ん) and retry remainder
            if (buffer[0] == 'n')
            {
                AppendCommitted(FormatKana("ん"));
            }
            else
            {
                AppendCommitted(buffer[0].ToString());
            }
            buffer = buffer[1..];
        }
    }

    public bool ToggleDakuten()
    {
        FlushPendingRomaji();
        return TransformLastChar(DakutenMap);
    }

    public bool ToggleHandakuten()
    {
        FlushPendingRomaji();
        return TransformLastChar(HandakutenMap);
    }

    public bool ToggleSmallKana()
    {
        FlushPendingRomaji();
        return TransformLastChar(SmallKanaMap);
    }

    public bool Backspace()
    {
        if (_pendingRomaji.Length > 0)
        {
            _pendingRomaji = _pendingRomaji[..^1];
            return true;
        }

        if (_committed.Length > 0)
        {
            _committed.Length--;
            return true;
        }

        return false;
    }

    public bool Clear()
    {
        if (!HasContent)
        {
            return false;
        }
        _committed.Clear();
        _pendingRomaji = string.Empty;
        return true;
    }

    public string FlushAndGetText()
    {
        FlushPendingRomaji();
        return _committed.ToString();
    }

    public void FlushPendingRomaji()
    {
        if (_pendingRomaji.Length == 0)
        {
            return;
        }

        if (_pendingRomaji == "n")
        {
            AppendCommitted(FormatKana("ん"));
        }
        else
        {
            AppendCommitted(_pendingRomaji);
        }
        _pendingRomaji = string.Empty;
    }

    private bool TransformLastChar(Dictionary<char, char> map)
    {
        if (_committed.Length == 0)
        {
            return false;
        }

        char last = _committed[^1];
        if (!map.TryGetValue(last, out char replaced))
        {
            return false;
        }

        _committed[^1] = replaced;
        return true;
    }

    private void AppendCommitted(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        int remaining = MaxLength - _committed.Length;
        if (remaining <= 0)
        {
            return;
        }

        if (text.Length > remaining)
        {
            _committed.Append(text.AsSpan(0, remaining));
        }
        else
        {
            _committed.Append(text);
        }
    }

    private string FormatKana(string hiragana)
    {
        return RomajiKatakanaMode ? ToKatakana(hiragana) : hiragana;
    }

    public static string ToKatakana(string hiragana)
    {
        var sb = new StringBuilder(hiragana.Length);
        foreach (char c in hiragana)
        {
            if (c is >= '\u3041' and <= '\u3096')
            {
                sb.Append((char)(c + 0x60));
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    private static bool IsVowel(char c) => c is 'a' or 'i' or 'u' or 'e' or 'o';
    private static bool IsVowelOrY(char c) => c is 'a' or 'i' or 'u' or 'e' or 'o' or 'y';

    private static Dictionary<string, string> BuildRomajiTable()
    {
        return new Dictionary<string, string>
        {
            // Vowels
            ["a"] = "あ", ["i"] = "い", ["u"] = "う", ["e"] = "え", ["o"] = "お",
            // K
            ["ka"] = "か", ["ki"] = "き", ["ku"] = "く", ["ke"] = "け", ["ko"] = "こ",
            ["kya"] = "きゃ", ["kyi"] = "きぃ", ["kyu"] = "きゅ", ["kye"] = "きぇ", ["kyo"] = "きょ",
            // G
            ["ga"] = "が", ["gi"] = "ぎ", ["gu"] = "ぐ", ["ge"] = "げ", ["go"] = "ご",
            ["gya"] = "ぎゃ", ["gyi"] = "ぎぃ", ["gyu"] = "ぎゅ", ["gye"] = "ぎぇ", ["gyo"] = "ぎょ",
            // S
            ["sa"] = "さ", ["si"] = "し", ["shi"] = "し", ["su"] = "す", ["se"] = "せ", ["so"] = "そ",
            ["sya"] = "しゃ", ["syi"] = "しぃ", ["syu"] = "しゅ", ["sye"] = "しぇ", ["syo"] = "しょ",
            ["sha"] = "しゃ", ["shu"] = "しゅ", ["she"] = "しぇ", ["sho"] = "しょ",
            // Z / J
            ["za"] = "ざ", ["zi"] = "じ", ["ji"] = "じ", ["zu"] = "ず", ["ze"] = "ぜ", ["zo"] = "ぞ",
            ["zya"] = "じゃ", ["zyi"] = "じぃ", ["zyu"] = "じゅ", ["zye"] = "じぇ", ["zyo"] = "じょ",
            ["ja"] = "じゃ", ["jya"] = "じゃ", ["ju"] = "じゅ", ["jyu"] = "じゅ", ["je"] = "じぇ", ["jye"] = "じぇ", ["jo"] = "じょ", ["jyo"] = "じょ",
            // T / C
            ["ta"] = "た", ["ti"] = "ち", ["chi"] = "ち", ["tu"] = "つ", ["tsu"] = "つ", ["te"] = "て", ["to"] = "と",
            ["tya"] = "ちゃ", ["tyi"] = "ちぃ", ["tyu"] = "ちゅ", ["tye"] = "ちぇ", ["tyo"] = "ちょ",
            ["cha"] = "ちゃ", ["chu"] = "ちゅ", ["che"] = "ちぇ", ["cho"] = "ちょ",
            ["cya"] = "ちゃ", ["cyu"] = "ちゅ", ["cye"] = "ちぇ", ["cyo"] = "ちょ",
            ["thi"] = "てぃ", ["thu"] = "てゅ", ["twu"] = "とぅ",
            ["tsa"] = "つぁ", ["tsi"] = "つぃ", ["tse"] = "つぇ", ["tso"] = "つぉ",
            // D
            ["da"] = "だ", ["di"] = "ぢ", ["du"] = "づ", ["de"] = "で", ["do"] = "ど",
            ["dya"] = "ぢゃ", ["dyi"] = "ぢぃ", ["dyu"] = "ぢゅ", ["dye"] = "ぢぇ", ["dyo"] = "ぢょ",
            ["dhi"] = "でぃ", ["dhu"] = "でゅ", ["dwu"] = "どぅ",
            // N
            ["na"] = "な", ["ni"] = "に", ["nu"] = "ぬ", ["ne"] = "ね", ["no"] = "の",
            ["nya"] = "にゃ", ["nyi"] = "にぃ", ["nyu"] = "にゅ", ["nye"] = "にぇ", ["nyo"] = "にょ",
            // H / F
            ["ha"] = "は", ["hi"] = "ひ", ["hu"] = "ふ", ["fu"] = "ふ", ["he"] = "へ", ["ho"] = "ほ",
            ["hya"] = "ひゃ", ["hyi"] = "ひぃ", ["hyu"] = "ひゅ", ["hye"] = "ひぇ", ["hyo"] = "ひょ",
            ["fa"] = "ふぁ", ["fi"] = "ふぃ", ["fe"] = "ふぇ", ["fo"] = "ふぉ", ["fya"] = "ふゃ", ["fyu"] = "ふゅ", ["fyo"] = "ふょ",
            // B
            ["ba"] = "ば", ["bi"] = "び", ["bu"] = "ぶ", ["be"] = "べ", ["bo"] = "ぼ",
            ["bya"] = "びゃ", ["byi"] = "びぃ", ["byu"] = "びゅ", ["bye"] = "びぇ", ["byo"] = "びょ",
            // P
            ["pa"] = "ぱ", ["pi"] = "ぴ", ["pu"] = "ぷ", ["pe"] = "ぺ", ["po"] = "ぽ",
            ["pya"] = "ぴゃ", ["pyi"] = "ぴぃ", ["pyu"] = "ぴゅ", ["pye"] = "ぴぇ", ["pyo"] = "ぴょ",
            // M
            ["ma"] = "ま", ["mi"] = "み", ["mu"] = "む", ["me"] = "め", ["mo"] = "も",
            ["mya"] = "みゃ", ["myi"] = "みぃ", ["myu"] = "みゅ", ["mye"] = "みぇ", ["myo"] = "みょ",
            // Y
            ["ya"] = "や", ["yu"] = "ゆ", ["yo"] = "よ",
            // R
            ["ra"] = "ら", ["ri"] = "り", ["ru"] = "る", ["re"] = "れ", ["ro"] = "ろ",
            ["rya"] = "りゃ", ["ryi"] = "りぃ", ["ryu"] = "りゅ", ["rye"] = "りぇ", ["ryo"] = "りょ",
            // W / V
            ["wa"] = "わ", ["wi"] = "うぃ", ["we"] = "うぇ", ["wo"] = "を", ["wha"] = "うぁ", ["whi"] = "うぃ", ["whe"] = "うぇ", ["who"] = "うぉ",
            ["va"] = "ゔぁ", ["vi"] = "ゔぃ", ["vu"] = "ゔ", ["ve"] = "ゔぇ", ["vo"] = "ゔぉ",
            // Small kana (l / x prefix)
            ["la"] = "ぁ", ["li"] = "ぃ", ["lu"] = "ぅ", ["le"] = "ぇ", ["lo"] = "ぉ",
            ["xa"] = "ぁ", ["xi"] = "ぃ", ["xu"] = "ぅ", ["xe"] = "ぇ", ["xo"] = "ぉ",
            ["lya"] = "ゃ", ["lyu"] = "ゅ", ["lyo"] = "ょ", ["ltu"] = "っ", ["ltsu"] = "っ", ["lwa"] = "ゎ",
            ["xya"] = "ゃ", ["xyu"] = "ゅ", ["xyo"] = "ょ", ["xtu"] = "っ", ["xtsu"] = "っ", ["xwa"] = "ゎ",
            // Punctuation shortcuts
            ["-"] = "ー",
        };
    }

    private static HashSet<string> BuildRomajiPrefixes(Dictionary<string, string> table)
    {
        var prefixes = new HashSet<string>(StringComparer.Ordinal);
        foreach (string key in table.Keys)
        {
            for (int len = 1; len < key.Length; len++)
            {
                prefixes.Add(key[..len]);
            }
        }
        prefixes.Add("n");
        return prefixes;
    }
}
