using System.IO;
using System.Text;
using Ude;

namespace Encodex.Services;

public class DetectionResult
{
    public Encoding? Encoding { get; init; }
    public string? EncodingName { get; init; }
    public bool IsBinary { get; init; }
}

/// <summary>
/// Detects the encoding of a text file. BOMs win first, then BOM-less UTF-32/UTF-16
/// from their null-byte layout (with strict decoding and a plausibility gate so
/// binaries and stray-NUL text files are never rewritten), then pure ASCII.
/// Remaining non-NUL text is decided by a multi-candidate competition: every
/// candidate must decode the sample strictly (ExceptionFallback) and produce
/// plausible text under a language-aware character scorer (script + character
/// frequency), with Ude's vote used only as an evidence-scaled prior rather than
/// trusted blindly. (Raw Ude misclassifies GBK "°" (A1 E3) as IBM866, turning it
/// into Cyrillic "бу" and then mojibake, and misclassifies Korean bytes as GBK.)
/// When no candidate is confident enough the result is "unknown" (no encoding),
/// which the converter reports as a failure instead of rewriting the file.
/// </summary>
public class EncodingDetector
{
    // Detection samples at most this prefix; both Detect overloads agree.
    private const int MaxDetectionBytes = 64 * 1024;

    // When the first 64 KB is pure ASCII, extra slices are sampled after the head,
    // around the middle and at the tail. Each slice is decoded on its own with
    // boundary-alignment tolerance (a slice may start/end in the middle of a
    // multibyte character; concatenating raw slices would create invalid sequences
    // and reject the true encoding).
    private const int ExtraSliceBytes = 16 * 1024;

    // BOM-less UTF-16/32 checks inspect the head for null-byte layout.
    private const int BomlessSampleBytes = 8192;

    private const int MinUtf32SampleBytes = 16;
    private const int MinUtf16NullBytes = 4;

    // Candidate score gates: below this a decoding is not trusted and the file is
    // reported as "unknown" (converter fails safely without rewriting). With no Ude
    // signal at all the bar is higher so unsupported single-byte encodings (Thai,
    // Arabic, ...) that happen to decode to low-quality Latin letters end up as
    // unknown instead of being silently rewritten as mojibake.
    private const double MinTrustedScore = 1.2;
    private const double MinTrustedScoreWithoutUde = 2.5;

    public const string Utf8NoBomName = "UTF-8 (无 BOM)";
    public const string Utf8BomName = "UTF-8 (带 BOM)";
    public const string AsciiName = "us-ascii";

    // Common Hanzi set built once at type initialization (CLR guarantees thread-safe
    // static init) from GB2312 Level-1 and Big5 Level-1 code grids.
    private static readonly HashSet<char> CommonHanzi = BuildCommonHanzi();

    // Frequency-skewed sets: real text is dominated by a few hundred frequent
    // characters, while a wrong-encoding decode produces a roughly uniform sample
    // of the whole valid grid. That is the signal separating real Korean (EUC-KR)
    // from Korean bytes misread as GB2312 Hanzi (and vice versa), whose byte range
    // overlaps completely (B0A1-C8FE).
    private static readonly HashSet<char> TopChinese = new(TopChineseChars);
    private static readonly HashSet<char> CommonHangul = new(CommonKoreanSyllables);

    // ~700 most frequent Simplified Chinese characters plus common engineering
    // vocabulary (temperature/voltage/sensor/...). Used only for comparative
    // frequency weighting, never as an allow-list.
    private const string TopChineseChars =
        "的一是不了在人有我他这个们中来上大为和国地到以说时要就出会可也你对生能而子那得于着下自之年过发后作里用道行所然家种事成方多经么去法学如都同现当没动面起看定天分还进好小部其些主样理心她本前开但因只从想实日军者意无力它与长把机十民第公此已工使情明性知全三又关点正业外将两高间由问很最重并物手应战向头文体政美相见被利什二等产或新己制身果加西斯月话合回特代内信表化老给世位次度门任常先海通教儿原东声提立及比员解水名真论处走义各入几口认条平系气题活尔更别打女变四神总何电数安少报才结反受目太量再感建务做接必场件计管期市直德资命山金指克许统区保至队形社便空决治展马科司五基眼书非则听白却界达光放强即像难且权思王象完设式色路记南品住告类求据程北边死张该交规万取拉格望觉术领共确传师观清今切院让识候带导争运笑飞风步改收根干造言联持组每济车亲极林服快办议往元英士证近失转夫令准布始怎呢存未远叫台单影具罗字爱击流备兵连调深商算质团集百需价花党华城石级整府离况亚请技际约示复病息究线似官火断精满支视消越器容照须九增研写称企八功吗包片史委乎查轻易早曾除农找装广显吧阿李标谈吃图念六引历首医局突专费号尽另周较注语仅考落青随选列武红响虽推势参希古众构温湿度传感器电压电流功率频率转速保护检测信号通道采样精度误差范围设定阈值开关状态系统参数初始化通信协议数据缓冲区长度字节接收发送校验故障报警指示灯正常异常停机启动运行模式手动自动实时控制算法滤波补偿校准配置寄存器端口中断事件任务线程内存栈队列缓存索引地址偏移量文件编码转换字符集内码外码标准规范协议栈接口函数变量常量数组指针结构体定义声明调用返回类型名称路径目录创建删除读取写入打开关闭保存加载刷新同步异步等待超时错误异常处理日志调试输出输入打印显示隐藏窗口界面按钮菜单列表选项默认值最大最小平均总和绝对值符号正负整数浮点长短短消息通知提示确认取消";

    // ~500 most frequent Hangul syllables with common endings (니다/세요/합니다...).
    private const string CommonKoreanSyllables =
        "가각간갈감갑강개객거건걸검게겨격결경계고곡곤골공과곽관광괴교구국군굴궁귀규그극근글금급기긴길김나낙난날남내냉너널넘네년노농높누눈느는늘능니니다달담답당대댁더덕던데도독돌동되된될두둔둘드득든들등디따땅때떠또뜨라락란람랑래량러런럼레려력련렬령로록론료류률르른를름리린림마막만말망매맥머먹먼멀메며면명모목몰무문물미민바박반받발방배백버번벌범법베변별병보복본볼부북분불비빈사산살삼상새생서선설성세센셀소속손송수숙순술스슥슬습시식신실심십싱아악안알암압앙애야약양어억언얼엄업없었에여역연열염영예오옥온올와완왕요욕용우운울움웃원월위유육윤으은을음응의이익인일임입있자작잔잘잠장재저적전절점정제조족존종좁주죽준중증지직진질집차착찬참창처천철첨첫청체초촉총최추출충취치친칠침카칸칼커코크큰클키타탁탄탈탐탕태택터토통퇴투트특파판팔패퍼페편평포표품풍피필하학한할함합항해핵행향허현혈형혜호혹혼홀화확환활황회효후훈휴흐흑흔흘흥희녕테센셔져돼봐줘워뭐게데거저그나너줄것등및또더잘못않않같많적좋없갔왔겠습";

    private static readonly (string Label, Encoding Enc)[] CoreLegacyCandidates =
    {
        ("GBK", Encoding.GetEncoding(936)),
        ("GB18030", Encoding.GetEncoding(54936)),
        ("Big5", Encoding.GetEncoding(950)),
        ("shift_jis", Encoding.GetEncoding(932)),
        ("euc-kr", Encoding.GetEncoding(51949)),
        ("EUC-JP", Encoding.GetEncoding(51932)),
        ("windows-1252", Encoding.GetEncoding(1252)),
        ("iso-8859-1", Encoding.GetEncoding(28591)),
    };

    // Extra single-byte code pages Ude may report that are non-stateful and safe
    // to offer (escape/stateful encodings like HZ-GB-2312, ISO-2022-JP, UTF-7 are
    // deliberately excluded: they can rewrite or swallow ordinary ASCII bytes).
    private static readonly HashSet<int> AllowedExtraCodePages = new()
    {
        1251, 20866, 866, 28595,   // Cyrillic
        1250, 28592, 852,          // Central European
        1253, 28597,               // Greek
        1256, 28596,               // Arabic
        1255, 28598,               // Hebrew
        1254, 28599,               // Turkish
        874                        // Thai
    };

    /// <summary>
    /// Every encoding name this detector can emit (and that manual correction in
    /// the file list should offer). Declared after AllowedExtraCodePages because
    /// C# initializes static fields in textual order.
    /// </summary>
    public static readonly string[] AllDetectedEncodingNames = BuildAllDetectedEncodingNames();

    public DetectionResult Detect(string filePath)
    {
        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        int headLength = (int)Math.Min(stream.Length, MaxDetectionBytes);
        var head = new byte[headLength];
        if (headLength > 0)
            ReadExactly(stream, head);

        bool complete = stream.Length <= MaxDetectionBytes;
        var result = DetectCore(head, complete);
        if (result.EncodingName != AsciiName || complete)
            return result;

        // Head is pure ASCII but the file continues: non-ASCII text may live
        // after the 64 KB prefix. Sample separate slices so the body is not missed
        // and so slice boundaries never corrupt multibyte sequences (each slice is
        // decoded independently with alignment tolerance).
        var offsets = BuildSliceOffsets(stream.Length);
        var slices = new List<byte[]>(offsets.Count);
        for (int i = 0; i < offsets.Count; i++)
        {
            long offset = offsets[i];
            int length = (int)Math.Min(ExtraSliceBytes, stream.Length - offset);
            if (length <= 0)
                continue;
            stream.Seek(offset, SeekOrigin.Begin);
            var slice = new byte[length];
            ReadExactly(stream, slice);
            slices.Add(slice);
        }
        return slices.Count == 0 ? result : DetectCoreSegments(slices, lastSegmentComplete: true);
    }

    public DetectionResult Detect(byte[] bytes)
    {
        if (bytes.Length == 0)
            return new DetectionResult();

        bool complete = bytes.Length <= MaxDetectionBytes;
        var head = complete ? bytes : TakePrefix(bytes, MaxDetectionBytes);
        var result = DetectCore(head, complete);
        if (result.EncodingName != AsciiName || complete)
            return result;

        var offsets = BuildSliceOffsets(bytes.Length);
        var slices = new List<byte[]>(offsets.Count);
        foreach (long offset in offsets)
        {
            int length = (int)Math.Min(ExtraSliceBytes, bytes.Length - offset);
            if (length <= 0)
                continue;
            var slice = new byte[length];
            Array.Copy(bytes, offset, slice, 0, length);
            slices.Add(slice);
        }
        return slices.Count == 0 ? result : DetectCoreSegments(slices, lastSegmentComplete: true);
    }

    /// <summary>Slice starts after the 64 KB ASCII head: right after the head,
    /// around the middle and at the tail, without overlaps.</summary>
    private static List<long> BuildSliceOffsets(long totalLength)
    {
        var offsets = new List<long> { MaxDetectionBytes };
        long mid = Math.Max(MaxDetectionBytes + ExtraSliceBytes, totalLength / 2 - ExtraSliceBytes / 2);
        if (mid < totalLength - ExtraSliceBytes)
            offsets.Add(mid);
        long tail = Math.Max(0, totalLength - ExtraSliceBytes);
        if (tail > offsets[offsets.Count - 1])
            offsets.Add(tail);
        return offsets;
    }

    private static DetectionResult DetectCore(byte[] bytes, bool complete)
    {
        if (bytes.Length == 0)
            return new DetectionResult();

        // 1. BOM detection first (UTF-32 BOMs before UTF-16 BOMs).
        var bom = DetectByBom(bytes);
        if (bom != null)
            return new DetectionResult { Encoding = bom.Value.Encoding, EncodingName = bom.Value.Name };

        // 2. Null-byte check: only BOM-less UTF-16/32 text may proceed; everything
        //    else with NUL bytes is treated as binary and never rewritten.
        if (ContainsNullBytes(bytes))
        {
            var utf32 = TryDetectUtf32WithoutBom(bytes);
            if (utf32 != null)
                return new DetectionResult { Encoding = utf32.Value.Encoding, EncodingName = utf32.Value.Name };

            var utf16 = TryDetectUtf16WithoutBom(bytes);
            if (utf16 != null)
                return new DetectionResult { Encoding = utf16.Value.Encoding, EncodingName = utf16.Value.Name };

            return new DetectionResult { IsBinary = true };
        }

        // 3. Pure ASCII: unambiguous and also valid UTF-8.
        bool hasHigh = false;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] >= 0x80)
            {
                hasHigh = true;
                break;
            }
        }
        if (!hasHigh)
            return new DetectionResult { Encoding = Encoding.ASCII, EncodingName = AsciiName };

        // 4. Non-ASCII BOM-less text: candidate competition with strict decoding.
        return DetectByCandidateScoring(new[] { bytes }, complete);
    }

    private static DetectionResult DetectCoreSegments(List<byte[]> slices, bool lastSegmentComplete)
    {
        foreach (var slice in slices)
        {
            for (int i = 0; i < slice.Length; i++)
            {
                if (slice[i] == 0)
                    return new DetectionResult { IsBinary = true };
            }
        }

        bool hasHigh = false;
        foreach (var slice in slices)
        {
            for (int i = 0; i < slice.Length; i++)
            {
                if (slice[i] >= 0x80)
                {
                    hasHigh = true;
                    break;
                }
            }
            if (hasHigh)
                break;
        }
        if (!hasHigh)
            return new DetectionResult { Encoding = Encoding.ASCII, EncodingName = AsciiName };

        return DetectByCandidateScoring(slices, lastSegmentComplete);
    }

    private static DetectionResult DetectByCandidateScoring(IReadOnlyList<byte[]> segments, bool lastSegmentComplete)
    {
        // Feed Ude the concatenated sample separated by newlines. Ude is byte-count
        // based and tolerant of isolated partial sequences; the strict decoders
        // below are the ones that need clean per-slice boundaries.
        byte[] udeInput;
        if (segments.Count == 1)
        {
            udeInput = segments[0];
        }
        else
        {
            var joined = new List<byte>();
            foreach (var seg in segments)
            {
                joined.AddRange(seg);
                joined.Add((byte)'\n');
            }
            udeInput = joined.ToArray();
        }

        string? udeName = null;
        double udeConfidence = 0;
        try
        {
            using var ms = new MemoryStream(udeInput);
            var detector = new CharsetDetector();
            detector.Feed(ms);
            detector.DataEnd();
            udeName = string.IsNullOrEmpty(detector.Charset) ? null : detector.Charset;
            udeConfidence = detector.Confidence;
        }
        catch
        {
            // If Ude fails for any reason, fall back purely on strict decoding + scoring.
        }

        int nonAsciiBytes = 0;
        foreach (var seg in segments)
        {
            for (int i = 0; i < seg.Length; i++)
            {
                if (seg[i] >= 0x80)
                    nonAsciiBytes++;
            }
        }

        var candidates = new List<Candidate>(CoreLegacyCandidates.Length + 2)
        {
            new Candidate
            {
                Label = Utf8NoBomName,
                Enc = new UTF8Encoding(false),
                UdeConfidence = IsUdeName(udeName, "utf-8") ? udeConfidence : 0,
                IsUtf8 = true,
                Priority = 0
            }
        };
        int priority = 1;
        foreach (var (label, enc) in CoreLegacyCandidates)
        {
            candidates.Add(new Candidate
            {
                Label = label,
                Enc = enc,
                UdeConfidence = UdeMatchesLabel(label, udeName) ? udeConfidence : 0,
                Priority = priority++
            });
        }

        // windows-1251 is always evaluated: Ude sometimes reports x-mac-cyrillic
        // or another wrong charset for short Russian text, and without this
        // candidate Russian bytes would be misread as Korean/Chinese.
        candidates.Add(new Candidate
        {
            Label = "windows-1251",
            Enc = Encoding.GetEncoding(1251),
            UdeConfidence = UdeMatchesLabel("windows-1251", udeName) ? udeConfidence : 0,
            IsCyrillic = true,
            Priority = 15
        });
        candidates.Add(new Candidate
        {
            Label = "IBM866",
            Enc = Encoding.GetEncoding(866),
            UdeConfidence = UdeMatchesLabel("IBM866", udeName) ? udeConfidence : 0,
            IsCyrillic = true,
            Priority = 16
        });

        if (udeName != null && !candidates.Any(c => NameMatchesUde(c.Label, udeName)))
        {
            var extra = ResolveExtraCandidateEncoding(udeName);
            if (extra != null && udeConfidence >= 0.5)
            {
                bool isCyrillic = extra.CodePage == 1251 || extra.CodePage == 20866 ||
                                  extra.CodePage == 866 || extra.CodePage == 28595;
                candidates.Add(new Candidate
                {
                    Label = CanonicalExtraLabel(udeName, extra),
                    Enc = extra,
                    UdeConfidence = udeConfidence,
                    IsCyrillic = isCyrillic,
                    Priority = 20
                });
            }
        }

        var decoded = new List<DecodedCandidate>(candidates.Count);
        foreach (var cand in candidates)
        {
            var strict = (Encoding)cand.Enc.Clone();
            strict.DecoderFallback = DecoderFallback.ExceptionFallback;

            string? combinedText = TryDecodeCandidate(strict, segments, lastSegmentComplete, cand.IsUtf8);
            if (combinedText == null)
                continue;

            var score = ScoreCandidateText(combinedText, cand.IsUtf8);
            int threeByteChars = 0;
            if (cand.IsUtf8)
            {
                for (int i = 0; i < combinedText.Length; i++)
                {
                    char c = combinedText[i];
                    if (char.IsHighSurrogate(c) && i + 1 < combinedText.Length && char.IsLowSurrogate(combinedText[i + 1]))
                    {
                        threeByteChars++;
                        i++;
                    }
                    else if (c >= 0x800)
                    {
                        threeByteChars++;
                    }
                }
            }

            decoded.Add(new DecodedCandidate
            {
                Cand = cand,
                Text = combinedText,
                Score = score.Score,
                PassGate = score.PassGate,
                ThreeByteChars = threeByteChars
            });
        }

        // Structural UTF-8 preference:
        // 1) strict-valid UTF-8 with a 3-byte/astral sequence (CJK, €, curly quotes…)
        //    and good text is UTF-8; random GBK bytes meeting strict UTF-8 that cleanly
        //    is vanishingly rare.
        // 2) short 2-byte-only UTF-8 (©, £, ·, é, naïve…) is accepted when Ude reports
        //    UTF-8 and the decoded text is genuinely plausible; dangerous collisions
        //    such as GBK "学校" → "ѧУ" (archaic Cyrillic) or "什么" → "ʲô" fail the
        //    plausibility checks first.
        foreach (var entry in decoded)
        {
            if (!entry.Cand.IsUtf8 || !entry.PassGate)
                continue;
            if (!IsUtf8TextAcceptable(entry.Text, udeConfidence))
                continue;

            bool threeByte = entry.ThreeByteChars >= 1 && entry.Score >= 2.5;
            bool udeTwoByte = IsUdeName(udeName, "utf-8") && udeConfidence >= 0.45 && entry.Score >= 1.5;
            if (threeByte || udeTwoByte)
            {
                return new DetectionResult
                {
                    Encoding = new UTF8Encoding(false),
                    EncodingName = Utf8NoBomName
                };
            }
        }

        DecodedCandidate? best = null;
        double bestScore = double.NegativeInfinity;
        foreach (var entry in decoded)
        {
            if (!entry.PassGate)
                continue;

            var cand = entry.Cand;
            if (cand.IsUtf8 && !IsUtf8TextAcceptable(entry.Text, udeConfidence))
                continue;

            double prior;
            if (cand.IsCyrillic)
            {
                // Cyrillic priors from Ude are only honored when the decoded text
                // itself looks like Russian (vowel share, word breaks, no box drawing).
                // Text shape alone earns a moderate prior because Ude often gives no
                // usable Russian verdict for short words (x-mac-cyrillic, null, ...).
                prior = LooksLikeCyrillicText(entry.Text)
                    ? (cand.UdeConfidence >= 0.85 ? 1.2 : 0.8)
                    : cand.UdeConfidence * Math.Min(0.25, nonAsciiBytes / 60.0);
            }
            else
            {
                // Scale Ude's prior by non-ASCII evidence size: Ude reports 0.99 even on
                // a single 2-byte sequence that happens to match a bigram.
                prior = cand.UdeConfidence * Math.Min(0.45, nonAsciiBytes / 60.0);
            }

            // High-confidence Ude verdict gets a bounded tie-breaking boost. It is
            // kept below the frequency-score gaps (common characters vs random grid)
            // so a clearly better script/frequency match still wins.
            if (cand.UdeConfidence >= 0.85)
                prior += 0.5;

            // Strict UTF-8 validity is a structural signal when the decoded text is
            // also plausible.
            double utf8Bonus = 0.0;
            if (cand.IsUtf8 && entry.Score > 1.5)
                utf8Bonus = entry.ThreeByteChars >= 1 ? 0.8 : 0.5;

            double total = entry.Score + prior + utf8Bonus - cand.Priority * 0.001;
            if (total > bestScore + 1e-9)
            {
                bestScore = total;
                best = entry;
            }
        }

        double trustedThreshold = udeName == null ? MinTrustedScoreWithoutUde : MinTrustedScore;
        if (best != null && bestScore >= trustedThreshold)
        {
            var enc = best.Cand.IsUtf8 ? new UTF8Encoding(false) : ResolveName(best.Cand.Label);
            if (enc != null)
                return new DetectionResult { Encoding = enc, EncodingName = best.Cand.Label };
        }

        // No candidate was confident enough (Ude had no signal and scores are low,
        // or every candidate failed strict decoding). Prefer "unknown" over guessing
        // a wrong single-byte encoding: the converter reports failures without
        // touching the source file instead of writing mojibake.
        if (decoded.Count == 0)
            return new DetectionResult { IsBinary = true };
        return new DetectionResult();
    }

    /// <summary>
    /// Decodes all segments with one candidate. Each segment may start/end in the
    /// middle of a multibyte character, so for each segment the decoder tries a few
    /// initial byte offsets and keeps the alignment with the best intrinsic text
    /// score. A segment ending at EOF (last segment when the whole tail is present)
    /// must decode completely, which rejects dangling/truncated sequences.
    /// Returns null when the bytes cannot be plausibly decoded in this encoding.
    /// </summary>
    private static string? TryDecodeCandidate(
        Encoding strictEncoding, IReadOnlyList<byte[]> segments, bool lastSegmentComplete, bool isUtf8)
    {
        var maxLen = segments.Max(s => s.Length);
        var chars = new char[maxLen + 8];
        if (segments.Count == 1)
        {
            return TryDecodeSegment(
                strictEncoding, segments[0], chars, skipStart: 0, flush: lastSegmentComplete, isUtf8);
        }

        var parts = new List<string>(segments.Count);
        for (int s = 0; s < segments.Count; s++)
        {
            var seg = segments[s];
            bool flush = s == segments.Count - 1 && lastSegmentComplete;
            string? bestText = null;
            double bestScore = double.NegativeInfinity;
            int maxSkip = Math.Min(3, Math.Max(0, seg.Length - 1));
            for (int skip = 0; skip <= maxSkip; skip++)
            {
                var text = TryDecodeSegment(strictEncoding, seg, chars, skip, flush, isUtf8);
                if (text == null)
                    continue;
                var scored = ScoreCandidateText(text, isUtf8);
                if (scored.Score > bestScore)
                {
                    bestScore = scored.Score;
                    bestText = text;
                }
            }
            if (bestText == null)
                return null;
            parts.Add(bestText);
        }
        return string.Join("\n", parts);
    }

    private static string? TryDecodeSegment(
        Encoding strictEncoding, byte[] segment, char[] chars, int skipStart, bool flush, bool isUtf8)
    {
        if (skipStart >= segment.Length)
            return string.Empty;
        try
        {
            var decoder = strictEncoding.GetDecoder();
            int count = decoder.GetChars(segment, skipStart, segment.Length - skipStart, chars, 0, flush);
            return new string(chars, 0, count);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>
    /// Additional plausibility checks for the UTF-8 candidate before it may win:
    /// mainly-defective scripts (archaic Cyrillic, modifier-letter soup) must not
    /// masquerade as UTF-8.
    /// </summary>
    private static bool IsUtf8TextAcceptable(string text, double udeConfidence)
    {
        if (IsCyrillicDominant(text) && !LooksLikeCyrillicText(text))
            return false;
        // 2-byte UTF-8 Hebrew/Arabic letters collide with common GBK rows; real
        // UTF-8 Hebrew/Arabic text makes Ude's UTF-8 prober confident (0.9+),
        // while an accidental GBK collision stays around 0.5.
        if (IsHebrewOrArabicDominant(text) && udeConfidence < 0.7)
            return false;
        return true;
    }

    private static bool IsHebrewOrArabicDominant(string text)
    {
        int rtl = 0, nonAscii = 0;
        foreach (char c in text)
        {
            if (c < 0x80)
                continue;
            nonAscii++;
            if ((c >= 0x0590 && c <= 0x05FF) || (c >= 0x0600 && c <= 0x06FF))
                rtl++;
        }
        return rtl > 0 && rtl * 2 >= nonAscii;
    }

    private static bool IsCyrillicDominant(string text)
    {
        int cyr = 0, nonAscii = 0;
        foreach (char c in text)
        {
            if (c < 0x80)
                continue;
            nonAscii++;
            if (IsCommonCyrillic(c))
                cyr++;
        }
        return cyr > 0 && cyr * 2 >= nonAscii;
    }

    private sealed class Candidate
    {
        public string Label { get; init; } = "";
        public Encoding Enc { get; init; } = null!;
        public double UdeConfidence { get; init; }
        public bool IsCyrillic { get; init; }
        public bool IsUtf8 { get; init; }
        public int Priority { get; init; }
    }

    private sealed class DecodedCandidate
    {
        public Candidate Cand { get; init; } = null!;
        public string Text { get; init; } = "";
        public double Score { get; init; }
        public bool PassGate { get; init; }
        public int ThreeByteChars { get; init; }
    }

    /// <summary>
    /// Scores decoded text by the average quality of its non-ASCII characters.
    /// Averaging per non-ASCII character (rather than summing raw points) prevents
    /// single-byte encodings from beating CJK encodings just by producing twice as
    /// many letters out of the same bytes. Character-frequency weighting separates
    /// real text from wrong-encoding decodes of the same byte grid. Also rejects
    /// text containing >2% C0/C1 controls, replacement chars or noncharacters.
    /// </summary>
    private static (double Score, bool PassGate) ScoreCandidateText(string text, bool isUtf8)
    {
        int total = 0, hardBad = 0, nonAsciiCount = 0;
        double nonAsciiScore = 0;
        int asciiLetters = 0, latinAccents = 0;

        for (int k = 0; k < text.Length; k++)
        {
            char ch = text[k];
            if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z'))
                asciiLetters++;
            else if (ch >= 0x00C0 && ch <= 0x024F && ch != 0x00D7 && ch != 0x00F7)
                latinAccents++;
        }

        int cyrCount = 0, cyrVowels = 0;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            total++;

            if (c == '\r' || c == '\n' || c == '\t' || c == '\f' || (c >= 0x20 && c <= 0x7E))
            {
                continue;
            }

            nonAsciiCount++;
            double w;
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                int cp = char.ConvertToUtf32(c, text[i + 1]);
                i++;
                w = cp >= 0x20000 && cp <= 0x3FFFF ? 2.8 : (cp >= 0x1F300 && cp <= 0x1FAFF ? 2.5 : 0.5);
            }
            else
            {
                w = ScoreNonAsciiChar(text, i, ref cyrCount, ref cyrVowels, ref hardBad,
                    latinAccents, asciiLetters + latinAccents, isUtf8);
            }
            nonAsciiScore += w;
        }

        if (cyrCount > 0)
        {
            double vowelRatio = (double)cyrVowels / cyrCount;
            double penalty = 0;
            if (cyrCount >= 2 && (vowelRatio < 0.28 || vowelRatio > 0.75))
                penalty += 3.5 * cyrCount;
            nonAsciiScore -= penalty;
        }

        bool pass = nonAsciiCount > 0 && hardBad * 50 <= nonAsciiCount;
        if (nonAsciiCount == 0 && total > 0 && hardBad == 0)
            pass = true;
        double avgNonAscii = nonAsciiCount > 0 ? nonAsciiScore / nonAsciiCount : 0.0;
        return (avgNonAscii, pass);
    }

    private static double ScoreNonAsciiChar(
        string text, int i, ref int cyrCount, ref int cyrVowels, ref int hardBad,
        int latinAccents, int totalLetters, bool isUtf8)
    {
        char c = text[i];
        char prev = i > 0 ? text[i - 1] : '\0';
        char next = i + 1 < text.Length ? text[i + 1] : '\0';

        // Control characters, C1 range, U+FFFD, stray BOM and noncharacters are
        // never normal prose; PUA and box-drawing are strong mojibake markers.
        if (c < 0x20 || (c >= 0x7F && c <= 0x9F) || c == 0xFFFD || c == 0xFEFF ||
            (c >= 0xFDD0 && c <= 0xFDEF) || (c & 0xFFFE) == 0xFFFE || char.IsSurrogate(c))
        {
            hardBad++;
            return -12.0;
        }

        // Hanzi: frequency-weighted. Real Chinese text is dominated by the top
        // ~700 frequent characters; random byte-pair decodes land uniformly on the
        // common grid, which is how Korean (EUC-KR) bytes get separated from GBK.
        if (c >= 0x4E00 && c <= 0x9FFF)
        {
            double w = TopChinese.Contains(c) ? 3.6 : (CommonHanzi.Contains(c) ? 2.7 : 1.0);
            // Only non-UTF-8 decodings can forge a Hanzi by swallowing ASCII bytes
            // from a Latin word (e.g. "na飗e" from naïve, prev='a' and next='e').
            if (!isUtf8 && prev >= 'a' && prev <= 'z' && next >= 'a' && next <= 'z')
                w -= 2.5;
            return w;
        }
        if (c >= 0x3400 && c <= 0x4DBF) return 0.8;

        // Hangul syllables: real Korean concentrates on a few hundred frequent
        // syllables, so a random Korean-grid decode gets low weight. This is what
        // separates Korean text from GBK Hanzi over the shared B0A1-C8FE byte rows.
        if (c >= 0xAC00 && c <= 0xD7A3)
            return CommonHangul.Contains(c) ? 3.6 : 2.0;
        if (c >= 0x3130 && c <= 0x318F) return 0.5; // Compatibility jamo

        // Common Chinese/Japanese punctuation appears constantly in real text.
        if (c == 0xFF0C || c == 0xFF0E || c == 0xFF1B || c == 0xFF1A || c == 0xFF1F || c == 0xFF01 ||
            c == 0xFF08 || c == 0xFF09 || c == 0x3001 || c == 0x3002 ||
            (c >= 0x3008 && c <= 0x3011) || c == 0x3014 || c == 0x3015)
            return 3.1;
        if ((c >= 0x3000 && c <= 0x303F) || (c >= 0xFF01 && c <= 0xFF60) || (c >= 0xFFE0 && c <= 0xFFEF)) return 1.5;
        if (c == 0x309B || c == 0x309C) return -2.0; // Combining voiced-sound marks, not normal kana
        if ((c >= 0x3040 && c <= 0x309F) || (c >= 0x30A0 && c <= 0x30FF)) return 3.0;
        if (c >= 0xFF61 && c <= 0xFF9F) return -2.0; // Half-width katakana (SJIS misread of GBK runs)

        // Cyrillic: only the common Russian/Ukrainian/Belarusian letters are
        // plausible prose; archaic/extended letters (U+0467 etc.) are exactly what
        // GBK bytes tend to produce when accidentally decoded as UTF-8 Cyrillic.
        if (c >= 0x0400 && c <= 0x04FF)
        {
            if (!IsCommonCyrillic(c))
                return 0.2;
            cyrCount++;
            if (IsCyrillicVowel(c)) cyrVowels++;
            double w = 2.4;
            if ((prev >= 'A' && prev <= 'Z') || (prev >= 'a' && prev <= 'z') ||
                (next >= 'A' && next <= 'Z') || (next >= 'a' && next <= 'z'))
                w -= 4.0; // Cyrillic glued to Latin letters (e.g. "буC") is unnatural
            if (prev >= 0x0430 && prev <= 0x044F && c >= 0x0410 && c <= 0x042F)
                w -= 3.0; // Lowercase→uppercase switch mid-word (mojibake shape)
            return w;
        }

        // Latin-1 symbols / technical symbols (°, ±, µ, ℃, ℉, №) are natural next
        // to ASCII units and suspicious when stacked against other Latin-1 chars.
        // "Bad" high neighbors are Latin-1 letters/symbols that are NOT friendly
        // technical symbols: adjacent pairs like "Â©" mark a mojibake cluster,
        // while "«»" or "×÷" are normal symbol pairs.
        bool AdjacentLatinHigh(char ch) => ch >= 0x80 && ch <= 0xFF && !IsFriendlyHighSymbol(ch);
        if (c == 0x00B0 || c == 0x00B1 || c == 0x00B5 || c == 0x2103 || c == 0x2109 || c == 0x2116)
            return AdjacentLatinHigh(prev) || AdjacentLatinHigh(next) ? -1.5 : 3.1;
        if (c == 0x00B2 || c == 0x00B3)
            return AdjacentLatinHigh(prev) || AdjacentLatinHigh(next) ? -1.5 : 2.5;
        if (c == 0x00D7 || c == 0x00F7)
            return AdjacentLatinHigh(prev) || AdjacentLatinHigh(next) ? -1.5 : 3.1; // × ÷
        if (c == 0x00BC || c == 0x00BD || c == 0x00BE)
            return AdjacentLatinHigh(prev) || AdjacentLatinHigh(next) ? -1.5 : 2.8; // ¼ ½ ¾
        if (c == 0x00A7 || c == 0x00A8 || c == 0x00AB || c == 0x00BB)
            return AdjacentLatinHigh(prev) || AdjacentLatinHigh(next) ? -1.5 : 2.8; // § ¨ « »
        if (c == 0x00A2 || c == 0x00A3 || c == 0x00A5 || c == 0x20AC)
            return AdjacentLatinHigh(prev) || AdjacentLatinHigh(next) ? -1.5 : 2.8; // ¢ £ ¥ €
        if (c == 0x00A9 || c == 0x00AE)
            return AdjacentLatinHigh(prev) || AdjacentLatinHigh(next) ? -1.5 : 2.5; // © ®
        if (c == 0x00B7)
            return AdjacentLatinHigh(prev) || AdjacentLatinHigh(next) ? -1.5 : 2.8; // · middle dot
        if (c == 0x00A1 || c == 0x00BF)
        {
            bool spaceBefore = i == 0 || char.IsWhiteSpace(prev) || prev == '(' || prev == '"' || prev == '\'';
            bool okNext = char.IsLetter(next) || char.IsWhiteSpace(next);
            return spaceBefore && okNext ? 0.5 : -3.0;
        }
        if (c >= 0x00C0 && c <= 0x024F && c != 0x00D7 && c != 0x00F7)
        {
            bool prevAsciiLetter = (prev >= 'A' && prev <= 'Z') || (prev >= 'a' && prev <= 'z');
            bool nextAsciiLetter = (next >= 'A' && next <= 'Z') || (next >= 'a' && next <= 'z');
            bool prevHighLetter = prev >= 0x00C0 && prev <= 0x024F && prev != 0x00D7 && prev != 0x00F7;
            bool nextHighLetter = next >= 0x00C0 && next <= 0x024F && next != 0x00D7 && next != 0x00F7;
            bool prevBadSym = prev >= 0x80 && !prevHighLetter && !IsFriendlyHighSymbol(prev);
            bool nextBadSym = next >= 0x80 && !nextHighLetter && !IsFriendlyHighSymbol(next);
            if (prevBadSym || nextBadSym) return -2.5;
            bool accentRatioOk = totalLetters <= 8 || (double)latinAccents / totalLetters <= 0.35;
            if (!accentRatioOk) return -1.0;
            if (prevAsciiLetter || nextAsciiLetter)
                return prevHighLetter || nextHighLetter ? 1.5 : 3.0;
            // Two accented letters adjacent with no ASCII context (e.g. "öô") is
            // not normal European word shape; isolated single accents are fine.
            return prevHighLetter || nextHighLetter ? 1.0 : 2.0;
        }
        if (c >= 0xA0 && c <= 0xBF)
        {
            bool adjHighSym = (prev >= 0xA0 && prev <= 0xBF) || (next >= 0xA0 && next <= 0xBF);
            return adjHighSym ? -2.5 : -0.2;
        }
        if (c == 0x00AD) return -6.0; // Soft hyphen (invisible mojibake marker)
        if ((c >= 0x0300 && c <= 0x036F) || (c >= 0x0591 && c <= 0x05BD) || (c >= 0x064B && c <= 0x0652))
            return -3.0; // Combining marks / niqqud / harakat

        // Other scripts with dedicated allowed code pages get normal text weight so
        // a Ude-reported Greek/Hebrew/Arabic/Thai file is decoded correctly.
        if (c >= 0x0590 && c <= 0x05FF) return 2.8; // Hebrew
        if (c >= 0x0600 && c <= 0x06FF) return 2.8; // Arabic
        if (c >= 0x0E00 && c <= 0x0E7F) return 2.8; // Thai

        // Greek: standard alphabet incl. accented letters is normal prose; archaic
        // and punctuation Greek codepoints are rare mojibake landing spots.
        if (c >= 0x0386 && c <= 0x03CE && c != 0x0387) return 3.6;
        if (c >= 0x0370 && c <= 0x03FF) return 0.5;

        // Punctuation.
        if (c == 0x2014 || c == 0x2026 || c == 0x201C || c == 0x201D || c == 0x2018 || c == 0x2019)
            return 2.8; // — … “ ” ‘ ’
        if (c == 0x2013) return 2.0; // En dash
        if (c >= 0x2000 && c <= 0x206F) return 1.5;
        if ((c >= 0xE000 && c <= 0xF8FF) || (c >= 0x2500 && c <= 0x259F)) return -8.0; // PUA / box drawing
        return 0.2;
    }

    private static bool IsFriendlyHighSymbol(char c)
    {
        return c == 0x00B0 || c == 0x00B1 || c == 0x00B5 || c == 0x00B7 || c == 0x00A9 ||
               c == 0x00AE || c == 0x00A2 || c == 0x00A3 || c == 0x00A5 || c == 0x00B2 ||
               c == 0x00B3 || c == 0x00D7 || c == 0x00F7 || c == 0x00A1 || c == 0x00BF ||
               c == 0x00A7 || c == 0x00A8 || c == 0x00AB || c == 0x00BB ||
               c == 0x00BC || c == 0x00BD || c == 0x00BE;
    }

    private static bool IsCommonCyrillic(char c)
    {
        // Russian (А-я, Ё/ё) plus Ukrainian/Belarusian common letters (Є І Ї Ґ Ў).
        if (c >= 0x0410 && c <= 0x044F) return true;
        switch (c)
        {
            case '\u0401': case '\u0451': // Ё ё
            case '\u0404': case '\u0454': // Є є
            case '\u0406': case '\u0456': // І і
            case '\u0407': case '\u0457': // Ї ї
            case '\u0490': case '\u0491': // Ґ ґ
            case '\u040E': case '\u045E': // Ў ў
                return true;
            default:
                return false;
        }
    }

    private static bool IsCyrillicVowel(char c)
    {
        return "аеёиоуыэюяАЕЁИОУЫЭЮЯіїєІЇЄ".IndexOf(c) >= 0;
    }

    /// <summary>Text-only Russian/Ukrainian plausibility (vowel share, word-break
    /// shape, no box drawing/controls). Used both for Cyrillic candidate priors and
    /// to reject accidental UTF-8-Cyrillic decodes of GBK bytes.</summary>
    private static bool LooksLikeCyrillicText(string text)
    {
        int cyr = 0, vowels = 0, archaic = 0, nonAscii = 0;
        foreach (char c in text)
        {
            if (c >= 0x80)
                nonAscii++;
            if (c >= 0x0400 && c <= 0x04FF)
            {
                if (!IsCommonCyrillic(c))
                {
                    archaic++;
                    continue;
                }
                cyr++;
                if (IsCyrillicVowel(c)) vowels++;
            }
            if ((c >= 0x2500 && c <= 0x259F) || c == 0xFFFD || (c >= 0x7F && c <= 0x9F))
                return false;
        }

        if (cyr < 4 || archaic > 0 || nonAscii == 0)
            return false;
        // Real Russian text is almost all Cyrillic letters among its non-ASCII
        // characters; random bytes decoded as windows-1251 interleave many
        // punctuation/symbol characters (~50%).
        if (cyr * 10 < nonAscii * 7)
            return false;
        double vowelRatio = (double)vowels / cyr;
        if (vowelRatio < 0.25 || vowelRatio > 0.68)
            return false;
        return true;
    }

    private static HashSet<char> BuildCommonHanzi()
    {
        var set = new HashSet<char>();

        // GB2312 Level-1 (3755 most frequent Simplified Chinese characters).
        var gbk = Encoding.GetEncoding(936);
        var b1 = new List<byte>(95 * 94 * 2);
        for (int lead = 0xB0; lead <= 0xD7; lead++)
        {
            for (int trail = 0xA1; trail <= 0xFE; trail++)
            {
                b1.Add((byte)lead);
                b1.Add((byte)trail);
            }
        }
        foreach (char c in gbk.GetString(b1.ToArray()))
        {
            if (c >= 0x4E00 && c <= 0x9FFF)
                set.Add(c);
        }

        // Big5 Level-1 (5401 most frequent Traditional Chinese characters).
        var big5 = Encoding.GetEncoding(950);
        var b2 = new List<byte>(35 * 157 * 2);
        for (int lead = 0xA4; lead <= 0xC6; lead++)
        {
            for (int trail = 0x40; trail <= 0xFE; trail++)
            {
                if (trail > 0x7E && trail < 0xA1)
                    continue;
                b2.Add((byte)lead);
                b2.Add((byte)trail);
            }
        }
        foreach (char c in big5.GetString(b2.ToArray()))
        {
            if (c >= 0x4E00 && c <= 0x9FFF)
                set.Add(c);
        }

        return set;
    }

    private static string[] BuildAllDetectedEncodingNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Utf8NoBomName, Utf8BomName,
            "utf-16LE", "utf-16BE", "utf-32LE", "utf-32BE",
            "GBK", "GB2312", "GB18030", "Big5", "shift_jis", "euc-kr", "EUC-JP",
            AsciiName, "iso-8859-1", "windows-1252"
        };
        foreach (int cp in AllowedExtraCodePages)
        {
            try
            {
                var e = Encoding.GetEncoding(cp);
                string label = CanonicalExtraLabel(e.WebName, e);
                names.Add(label);
            }
            catch
            {
                // Skip code pages unavailable on this runtime.
            }
        }
        var result = names.ToList();
        // Keep the primary common names first in a stable, friendly order.
        var primary = new[]
        {
            Utf8NoBomName, Utf8BomName, "utf-16LE", "utf-16BE", "utf-32LE", "utf-32BE",
            "GBK", "GB2312", "GB18030", "Big5", "shift_jis", "euc-kr", "EUC-JP",
            AsciiName, "windows-1252", "iso-8859-1"
        };
        var ordered = new List<string>(result.Count);
        foreach (string p in primary)
        {
            if (names.Contains(p))
            {
                ordered.Add(result.First(n => string.Equals(n, p, StringComparison.OrdinalIgnoreCase)));
            }
        }
        foreach (string n in result)
        {
            if (!primary.Contains(n, StringComparer.OrdinalIgnoreCase))
                ordered.Add(n);
        }
        return ordered.ToArray();
    }

    private static string NormUde(string s) => s.Replace("-", "").Replace("_", "").ToLowerInvariant();

    private static bool IsUdeName(string? ude, string target)
        => !string.IsNullOrEmpty(ude) && NormUde(ude!) == NormUde(target);

    private static bool UdeMatchesLabel(string label, string? ude)
    {
        if (string.IsNullOrEmpty(ude))
            return false;
        if (label == "GBK" || label == "GB18030")
            return IsUdeName(ude, "gb18030") || IsUdeName(ude, "GB2312") || IsUdeName(ude, "GBK");
        return IsUdeName(ude, label);
    }

    private static bool NameMatchesUde(string label, string ude)
    {
        if (label == Utf8NoBomName)
            return IsUdeName(ude, "utf-8");
        return UdeMatchesLabel(label, ude) || IsUdeName(label, ude);
    }

    private static Encoding? ResolveExtraCandidateEncoding(string name)
    {
        if (name.StartsWith("HZ", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("ISO-2022", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("UTF-7", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("UTF-16", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("UTF-32", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("x-", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            var encoding = Encoding.GetEncoding(name);
            return AllowedExtraCodePages.Contains(encoding.CodePage) ? encoding : null;
        }
        catch
        {
            return null;
        }
    }

    private static string CanonicalExtraLabel(string udeName, Encoding encoding)
    {
        if (encoding.CodePage == 1251) return "windows-1251";
        if (encoding.CodePage == 20866) return "KOI8-R";
        if (encoding.CodePage == 866) return "IBM866";
        if (encoding.CodePage == 28595) return "ISO-8859-5";
        if (encoding.CodePage == 28597) return "ISO-8859-7";
        if (encoding.CodePage == 28596) return "ISO-8859-6";
        if (encoding.CodePage == 28598) return "ISO-8859-8";
        if (encoding.CodePage == 28599) return "ISO-8859-9";
        if (encoding.CodePage == 28592) return "ISO-8859-2";
        if (encoding.CodePage == 874) return "windows-874";
        return encoding.WebName;
    }

    /// <summary>
    /// Resolves a detection/candidate encoding name (including the two BOM-aware
    /// UTF-8 display names) to an encoding; returns null when unrecognizable.
    /// </summary>
    public static Encoding? ResolveName(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return null;
        if (name == Utf8NoBomName)
            return new UTF8Encoding(false);
        if (name == Utf8BomName)
            return new UTF8Encoding(true);
        if (name == AsciiName)
            return Encoding.ASCII;
        try
        {
            return Encoding.GetEncoding(name);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Returns the byte length of a physical BOM at the start of
    /// <paramref name="head"/> (0 when absent). Checks 4-byte UTF-32 BOMs first.</summary>
    internal static int GetPhysicalBomLength(byte[] head, int headCount)
    {
        if (headCount >= 4 && head[0] == 0x00 && head[1] == 0x00 && head[2] == 0xFE && head[3] == 0xFF)
            return 4;
        if (headCount >= 4 && head[0] == 0xFF && head[1] == 0xFE && head[2] == 0x00 && head[3] == 0x00)
            return 4;
        if (headCount >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF)
            return 3;
        if (headCount >= 2 && ((head[0] == 0xFF && head[1] == 0xFE) || (head[0] == 0xFE && head[1] == 0xFF)))
            return 2;
        return 0;
    }

    /// <summary>.NET Framework has no Stream.ReadExactly: read until the buffer is full.</summary>
    private static void ReadExactly(Stream stream, byte[] buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = stream.Read(buffer, offset, buffer.Length - offset);
            if (read == 0)
                throw new EndOfStreamException();
            offset += read;
        }
    }

    private static (Encoding Encoding, string Name)? DetectByBom(byte[] bytes)
    {
        int bomLength = GetPhysicalBomLength(bytes, bytes.Length);
        if (bomLength == 0)
            return null;
        if (bomLength == 4 && bytes[0] == 0x00)
            return (new UTF32Encoding(bigEndian: true, byteOrderMark: true), "utf-32BE");
        if (bomLength == 4)
            return (new UTF32Encoding(bigEndian: false, byteOrderMark: true), "utf-32LE");
        if (bomLength == 3)
            return (new UTF8Encoding(true), Utf8BomName);
        if (bytes[0] == 0xFF)
            return (new UnicodeEncoding(false, true), "utf-16LE");
        return (new UnicodeEncoding(true, true), "utf-16BE");
    }

    private static bool ContainsNullBytes(byte[] bytes)
    {
        int checkLength = Math.Min(bytes.Length, BomlessSampleBytes);
        for (int i = 0; i < checkLength; i++)
        {
            if (bytes[i] == 0)
                return true;
        }
        return false;
    }

    private static (Encoding Encoding, string Name)? TryDetectUtf32WithoutBom(byte[] bytes)
    {
        int checkLength = Math.Min(bytes.Length, BomlessSampleBytes);
        checkLength -= checkLength % 4;
        if (checkLength < MinUtf32SampleBytes)
            return null;

        var sample = checkLength == bytes.Length ? bytes : TakePrefix(bytes, checkLength);
        int units = checkLength / 4;
        int nulls0 = 0, nulls1 = 0, nulls2 = 0, nulls3 = 0;
        for (int i = 0; i < checkLength; i += 4)
        {
            if (sample[i] == 0) nulls0++;
            if (sample[i + 1] == 0) nulls1++;
            if (sample[i + 2] == 0) nulls2++;
            if (sample[i + 3] == 0) nulls3++;
        }

        bool leLike = (double)nulls2 / units >= 0.8 && (double)nulls3 / units >= 0.8
            && (double)nulls0 / units <= 0.2;
        bool beLike = (double)nulls0 / units >= 0.8 && (double)nulls1 / units >= 0.8
            && (double)nulls3 / units <= 0.2;

        if (leLike)
        {
            var strictLe = new UTF32Encoding(bigEndian: false, byteOrderMark: false, throwOnInvalidCharacters: true);
            var score = TryStrictDecodeScore(sample, strictLe);
            if (score != null && IsPlausibleUtf16Text(score.Value))
                return (new UTF32Encoding(bigEndian: false, byteOrderMark: false), "utf-32LE");
        }

        if (beLike)
        {
            var strictBe = new UTF32Encoding(bigEndian: true, byteOrderMark: false, throwOnInvalidCharacters: true);
            var score = TryStrictDecodeScore(sample, strictBe);
            if (score != null && IsPlausibleUtf16Text(score.Value))
                return (new UTF32Encoding(bigEndian: true, byteOrderMark: false), "utf-32BE");
        }

        return null;
    }

    private static (Encoding Encoding, string Name)? TryDetectUtf16WithoutBom(byte[] bytes)
    {
        int checkLength = Math.Min(bytes.Length, BomlessSampleBytes);
        checkLength -= checkLength % 2;
        if (checkLength < 2)
            return null;

        var sample = checkLength == bytes.Length ? bytes : TakePrefix(bytes, checkLength);

        int nullCount = 0;
        for (int i = 0; i < sample.Length; i++)
        {
            if (sample[i] == 0)
                nullCount++;
        }
        if (nullCount < MinUtf16NullBytes || nullCount * 100 < sample.Length)
            return null;

        var strictLe = new UnicodeEncoding(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
        var strictBe = new UnicodeEncoding(bigEndian: true, byteOrderMark: false, throwOnInvalidBytes: true);
        var leScore = TryStrictDecodeScore(sample, strictLe);
        var beScore = TryStrictDecodeScore(sample, strictBe);

        bool leOk = leScore != null && IsPlausibleUtf16Text(leScore.Value);
        bool beOk = beScore != null && IsPlausibleUtf16Text(beScore.Value);
        if (!leOk && !beOk)
            return null;

        bool bigEndian;
        if (leOk && !beOk)
            bigEndian = false;
        else if (beOk && !leOk)
            bigEndian = true;
        else
            bigEndian = ChooseBigEndian(leScore!.Value, beScore!.Value, sample);

        return bigEndian
            ? (new UnicodeEncoding(bigEndian: true, byteOrderMark: false), "utf-16BE")
            : (new UnicodeEncoding(bigEndian: false, byteOrderMark: false), "utf-16LE");
    }

    private static bool ChooseBigEndian(
        (int Good, int Bad, int Total) leScore,
        (int Good, int Bad, int Total) beScore,
        byte[] sample)
    {
        if (leScore.Bad != beScore.Bad)
            return beScore.Bad < leScore.Bad;

        double leGoodRatio = (double)leScore.Good / leScore.Total;
        double beGoodRatio = (double)beScore.Good / beScore.Total;
        if (leGoodRatio != beGoodRatio)
            return beGoodRatio > leGoodRatio;

        int nullsOnOdd = 0, nullsOnEven = 0;
        for (int i = 0; i < sample.Length; i++)
        {
            if (sample[i] != 0)
                continue;
            if ((i & 1) == 1)
                nullsOnOdd++;
            else
                nullsOnEven++;
        }
        return nullsOnEven > nullsOnOdd;
    }

    private static (int Good, int Bad, int Total)? TryStrictDecodeScore(byte[] sample, Encoding encoding)
    {
        string text;
        try
        {
            text = encoding.GetString(sample);
        }
        catch
        {
            return null;
        }
        return ScoreUtf16Text(text);
    }

    private static bool IsPlausibleUtf16Text((int Good, int Bad, int Total) score)
    {
        return score.Total > 0
            && score.Bad * 100 <= score.Total
            && score.Good * 10 >= score.Total * 8;
    }

    private static (int Good, int Bad, int Total) ScoreUtf16Text(string text)
    {
        int good = 0, bad = 0, total = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                good++;
                total++;
                i++;
                continue;
            }

            total++;
            if (c == '\t' || c == '\n' || c == '\r' || IsGoodUtf16Char(c))
                good++;
            else if (char.IsSurrogate(c) || IsBadUtf16Char(c))
                bad++;
        }
        return (good, bad, total);
    }

    private static bool IsGoodUtf16Char(char c)
    {
        return (c >= 0x20 && c <= 0x7E)
            || (c >= 0xA0 && c <= 0x24F)
            || (c >= 0x370 && c <= 0x4FF)
            || (c >= 0x2000 && c <= 0x206F)
            || (c >= 0x3000 && c <= 0x30FF)
            || (c >= 0x3400 && c <= 0x4DBF)
            || (c >= 0x4E00 && c <= 0x9FFF)
            || (c >= 0xAC00 && c <= 0xD7AF)
            || (c >= 0xFF00 && c <= 0xFFEF);
    }

    private static bool IsBadUtf16Char(char c)
    {
        if (c < 0x20 || (c >= 0x7F && c <= 0x9F))
            return true;
        if (c >= 0xE000 && c <= 0xF8FF)
            return true;
        if (c >= 0xFDD0 && c <= 0xFDEF)
            return true;
        return (c & 0xFFFE) == 0xFFFE;
    }

    private static byte[] TakePrefix(byte[] bytes, int length)
    {
        var sample = new byte[length];
        Array.Copy(bytes, sample, length);
        return sample;
    }
}
