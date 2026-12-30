using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;
using System.Threading.Tasks;

namespace UniversityTodos.Services;

/// <summary>端侧轻量神经网络单条实体标注片段。</summary>
public readonly record struct NeuralEntitySpan(int Start, int Length, string Label, string Text);

/// <summary>端侧轻量神经网络推理输出。</summary>
public sealed class NeuralTagResult
{
    public required List<NeuralEntitySpan> Entities { get; init; }
    public required float ActionableProbability { get; init; }
    public required int CategoryIndex { get; init; }
    public required string CategoryLabel { get; init; }

    public string? PrimaryTitle => FirstText("TITLE");
    public string? PrimaryLocation => FirstText("LOC");
    public IReadOnlyList<string> TimeExpressions => AllTexts("TIME");
    public IReadOnlyList<string> LocationExpressions => AllTexts("LOC");

    private string? FirstText(string label)
    {
        foreach (var e in Entities)
            if (e.Label == label && !string.IsNullOrWhiteSpace(e.Text))
                return e.Text.Trim();
        return null;
    }

    private List<string> AllTexts(string label)
    {
        var list = new List<string>();
        foreach (var e in Entities)
            if (e.Label == label && !string.IsNullOrWhiteSpace(e.Text))
                list.Add(e.Text.Trim());
        return list;
    }
}

/// <summary>
/// 纯 C# 零原生依赖端侧神经网络推理引擎，支持：
/// <list type="bullet">
/// <item><b>UTNR v2</b>：预训练中文 BERT Transformer（如 MiniRBT-H256 6 层 8 头 + 逐行 INT8 + CRF，约 6.8 MB，覆盖 7,000+ 真实汉字）；</item>
/// <item><b>UTNR v1</b>：超轻量 IDCNN + CRF 模型（约 170–410 KB，向后兼容）。</item>
/// </list>
/// 完全兼容 NativeAOT / PublishTrimmed，不依赖 ONNX Runtime 或任何外部动态库。
/// </summary>
public sealed class NeuralMessageTagger
{
    public static readonly string[] CategoryNames =
        ["群通知", "会议", "讲座", "作业", "考试", "实验", "志愿"];

    private static readonly string[] TagNames =
        ["O", "B-TITLE", "I-TITLE", "B-LOC", "I-LOC", "B-TIME", "I-TIME"];

    private const string EmbeddedResourceSuffix = "smart_ner_v1.utner";

    private static readonly Lazy<NeuralMessageTagger?> DefaultInstance = new(TryLoadEmbedded);

    /// <summary>全局懒加载单例（首次解析时加载，应用冷启动零开销）。</summary>
    public static NeuralMessageTagger? Default => DefaultInstance.Value;

    public static bool IsAvailable => Default is not null;

    public int FormatVersion { get; }
    public int VocabSize { get; }
    public int HiddenDim { get; }
    public int NumLayers { get; }

    private readonly int _numTags;
    private readonly int _numCats;
    private readonly int _maxSeqLen;
    private readonly Dictionary<char, int> _vocab;

    // 共享输出头与 CRF
    private readonly float[] _tagHeadW;
    private readonly float[] _tagHeadB;
    private readonly float[] _crfStart;
    private readonly float[] _crfEnd;
    private readonly float[] _crfTrans;
    private readonly float[] _actHeadW;
    private readonly float _actHeadB;
    private readonly float[] _catHeadW;
    private readonly float[] _catHeadB;

    // ---- UTNR v2 (Pretrained BERT Transformer) ----
    private sealed class BertLayerWeights
    {
        public required float[] Qw, Qb, Kw, Kb, Vw, Vb, Ow, Ob, AttnLnW, AttnLnB;
        public required float[] InterW, InterB, OutW, OutB, OutLnW, OutLnB;
    }

    private readonly int _intermediateDim;
    private readonly int _numHeads;
    private readonly float _lnEps;
    private readonly float[]? _bertWordEmb;
    private readonly float[]? _bertPosEmb;
    private readonly float[]? _bertEmbLnW;
    private readonly float[]? _bertEmbLnB;
    private readonly BertLayerWeights[]? _bertLayers;

    // ---- UTNR v1 (IDCNN legacy fallback) ----
    private readonly int _embDim;
    private readonly int _charFeatDim;
    private readonly int[]? _dilations;
    private readonly int[]? _kernels;
    private readonly float[]? _v1Embedding;
    private readonly float[]? _v1InProjW;
    private readonly float[]? _v1InProjB;
    private readonly float[]? _v1InLnW;
    private readonly float[]? _v1InLnB;
    private readonly float[][][]? _v1ConvWTaps;
    private readonly float[][]? _v1ConvB;
    private readonly float[][]? _v1LnW;
    private readonly float[][]? _v1LnB;

    private NeuralMessageTagger(BinaryReader br)
    {
        var magic = br.ReadBytes(4);
        if (magic.Length != 4 || magic[0] != (byte)'U' || magic[1] != (byte)'T'
            || magic[2] != (byte)'N' || magic[3] != (byte)'R')
            throw new InvalidDataException("Invalid UTNR neural weight header.");

        var version = br.ReadUInt32();
        FormatVersion = checked((int)version);

        if (version == 2)
        {
            VocabSize = br.ReadInt32();
            HiddenDim = br.ReadInt32();
            _intermediateDim = br.ReadInt32();
            NumLayers = br.ReadInt32();
            _numHeads = br.ReadInt32();
            _numTags = br.ReadInt32();
            _numCats = br.ReadInt32();
            _maxSeqLen = br.ReadInt32();
            _ = br.ReadInt32(); // reserved
            _lnEps = br.ReadSingle();

            _vocab = new Dictionary<char, int>(VocabSize);
            for (var i = 0; i < VocabSize; i++)
            {
                var code = br.ReadUInt16();
                if (i >= 4 && code != 0 && code < 0xFFFD)
                    _vocab[(char)code] = i;
            }

            _bertWordEmb = ReadPerRowInt8Dequantized(br);
            _bertPosEmb = ReadPerRowInt8Dequantized(br);
            _bertEmbLnW = ReadFp32(br);
            _bertEmbLnB = ReadFp32(br);

            _bertLayers = new BertLayerWeights[NumLayers];
            for (var l = 0; l < NumLayers; l++)
            {
                _bertLayers[l] = new BertLayerWeights
                {
                    Qw = ReadPerRowInt8Dequantized(br),
                    Qb = ReadFp32(br),
                    Kw = ReadPerRowInt8Dequantized(br),
                    Kb = ReadFp32(br),
                    Vw = ReadPerRowInt8Dequantized(br),
                    Vb = ReadFp32(br),
                    Ow = ReadPerRowInt8Dequantized(br),
                    Ob = ReadFp32(br),
                    AttnLnW = ReadFp32(br),
                    AttnLnB = ReadFp32(br),
                    InterW = ReadPerRowInt8Dequantized(br),
                    InterB = ReadFp32(br),
                    OutW = ReadPerRowInt8Dequantized(br),
                    OutB = ReadFp32(br),
                    OutLnW = ReadFp32(br),
                    OutLnB = ReadFp32(br),
                };
            }

            _tagHeadW = ReadFp32(br);
            _tagHeadB = ReadFp32(br);
            _crfStart = ReadFp32(br);
            _crfEnd = ReadFp32(br);
            _crfTrans = ReadFp32(br);
            _actHeadW = ReadFp32(br);
            _actHeadB = ReadFp32(br)[0];
            _catHeadW = ReadFp32(br);
            _catHeadB = ReadFp32(br);
        }
        else if (version == 1)
        {
            VocabSize = br.ReadInt32();
            _embDim = br.ReadInt32();
            _charFeatDim = br.ReadInt32();
            HiddenDim = br.ReadInt32();
            NumLayers = br.ReadInt32();
            _numTags = br.ReadInt32();
            _numCats = br.ReadInt32();
            _maxSeqLen = br.ReadInt32();
            _lnEps = 1e-5f;

            _dilations = new int[NumLayers];
            for (var i = 0; i < NumLayers; i++) _dilations[i] = br.ReadInt32();
            _kernels = new int[NumLayers];
            for (var i = 0; i < NumLayers; i++) _kernels[i] = br.ReadInt32();

            _vocab = new Dictionary<char, int>(VocabSize);
            for (var i = 0; i < VocabSize; i++)
            {
                var code = br.ReadUInt16();
                if (i >= 2 && code != 0 && code != 0xFFFF)
                    _vocab[(char)code] = i;
            }

            _v1Embedding = ReadTensorInt8Dequantized(br);
            _v1InProjW = ReadTensorInt8Dequantized(br);
            _v1InProjB = ReadFp32(br);
            _v1InLnW = ReadFp32(br);
            _v1InLnB = ReadFp32(br);

            _v1ConvWTaps = new float[NumLayers][][];
            _v1ConvB = new float[NumLayers][];
            _v1LnW = new float[NumLayers][];
            _v1LnB = new float[NumLayers][];

            for (var l = 0; l < NumLayers; l++)
            {
                var rawConv = ReadTensorInt8Dequantized(br);
                var kSize = _kernels[l];
                var taps = new float[kSize][];
                for (var k = 0; k < kSize; k++)
                    taps[k] = new float[HiddenDim * HiddenDim];

                for (var oc = 0; oc < HiddenDim; oc++)
                {
                    var ocBaseRaw = oc * HiddenDim * kSize;
                    var ocBaseTap = oc * HiddenDim;
                    for (var ic = 0; ic < HiddenDim; ic++)
                    {
                        var icBaseRaw = ocBaseRaw + ic * kSize;
                        for (var k = 0; k < kSize; k++)
                            taps[k][ocBaseTap + ic] = rawConv[icBaseRaw + k];
                    }
                }

                _v1ConvWTaps[l] = taps;
                _v1ConvB[l] = ReadFp32(br);
                _v1LnW[l] = ReadFp32(br);
                _v1LnB[l] = ReadFp32(br);
            }

            _tagHeadW = ReadFp32(br);
            _tagHeadB = ReadFp32(br);
            _crfStart = ReadFp32(br);
            _crfEnd = ReadFp32(br);
            _crfTrans = ReadFp32(br);
            _actHeadW = ReadFp32(br);
            _actHeadB = ReadFp32(br)[0];
            _catHeadW = ReadFp32(br);
            _catHeadB = ReadFp32(br);
        }
        else
        {
            throw new InvalidDataException($"Unsupported UTNR version: {version}");
        }
    }

    public static NeuralMessageTagger LoadFromStream(Stream stream)
    {
        using var br = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        return new NeuralMessageTagger(br);
    }

    public static NeuralMessageTagger LoadFromFile(string path)
    {
        using var fs = File.OpenRead(path);
        return LoadFromStream(fs);
    }

    private static NeuralMessageTagger? TryLoadEmbedded()
    {
        try
        {
            var asm = typeof(NeuralMessageTagger).Assembly;
            string? resName = null;
            foreach (var name in asm.GetManifestResourceNames())
            {
                if (name.EndsWith(EmbeddedResourceSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    resName = name;
                    break;
                }
            }
            if (resName is null) return null;
            using var stream = asm.GetManifestResourceStream(resName);
            return stream is null ? null : LoadFromStream(stream);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>对单段文本执行前向推理，返回实体片段、有效通知概率与分类结果（线程安全）。</summary>
    public NeuralTagResult Predict(string rawText)
    {
        if (string.IsNullOrEmpty(rawText))
        {
            return new NeuralTagResult
            {
                Entities = [],
                ActionableProbability = 0f,
                CategoryIndex = 0,
                CategoryLabel = CategoryNames[0],
            };
        }

        return FormatVersion == 2
            ? PredictBertV2(rawText)
            : PredictIdCnnV1(rawText);
    }

    // ==================== UTNR v2: 预训练中文 BERT Transformer + CRF ====================

    private NeuralTagResult PredictBertV2(string rawText)
    {
        var maxChars = _maxSeqLen - 2;
        var charLen = Math.Min(rawText.Length, maxChars);
        var seqLen = charLen + 2; // [CLS] + chars + [SEP]
        var H = HiddenDim;
        var I = _intermediateDim;
        var heads = _numHeads;
        var headDim = H / heads;
        var invSqrtHeadDim = 1f / MathF.Sqrt(headDim);

        var wordEmb = _bertWordEmb!;
        var posEmb = _bertPosEmb!;
        var embLnW = _bertEmbLnW!;
        var embLnB = _bertEmbLnB!;
        var layers = _bertLayers!;

        // 1. Embeddings: word + (pos + tokType0) -> LayerNorm
        var h = new float[seqLen * H];
        var tokenIds = new int[seqLen];
        tokenIds[0] = 2; // [CLS]
        for (var i = 0; i < charLen; i++)
        {
            var ch = char.ToLowerInvariant(rawText[i]);
            tokenIds[i + 1] = _vocab.TryGetValue(ch, out var id) ? id : 1; // 1 = [UNK]
        }
        tokenIds[seqLen - 1] = 3; // [SEP]

        for (var t = 0; t < seqLen; t++)
        {
            var hOff = t * H;
            var wOff = tokenIds[t] * H;
            var pOff = t * H;
            for (var c = 0; c < H; c++)
                h[hOff + c] = wordEmb[wOff + c] + posEmb[pOff + c];
            ApplyLayerNormInPlace(h, hOff, H, embLnW, embLnB, _lnEps);
        }

        // 复用缓冲区，零每层重复 GC 分配
        var q = new float[seqLen * H];
        var k = new float[seqLen * H];
        var v = new float[seqLen * H];
        var ctx = new float[seqLen * H];
        var attnOut = new float[seqLen * H];
        var ffnInter = new float[seqLen * I];
        var nextH = new float[seqLen * H];
        var useParallel = seqLen >= 24 && Environment.ProcessorCount >= 4;

        // 2. 6 层标准 BERT Transformer Encoder
        for (var l = 0; l < NumLayers; l++)
        {
            var lw = layers[l];

            // Q / K / V 线性投影
            void ProjectQkv(int t)
            {
                var off = t * H;
                LinearRow(h, off, lw.Qw, lw.Qb, q, off, H, H);
                LinearRow(h, off, lw.Kw, lw.Kb, k, off, H, H);
                LinearRow(h, off, lw.Vw, lw.Vb, v, off, H, H);
            }
            if (useParallel) Parallel.For(0, seqLen, ProjectQkv);
            else for (var t = 0; t < seqLen; t++) ProjectQkv(t);

            // Multi-Head Self-Attention
            void ComputeHead(int head)
            {
                var hBase = head * headDim;
                var scores = new float[seqLen];
                for (var t = 0; t < seqLen; t++)
                {
                    var qOff = t * H + hBase;
                    var maxS = float.NegativeInfinity;
                    for (var s = 0; s < seqLen; s++)
                    {
                        var dot = Dot(q, qOff, k, s * H + hBase, headDim) * invSqrtHeadDim;
                        scores[s] = dot;
                        if (dot > maxS) maxS = dot;
                    }
                    var sumExp = 0f;
                    for (var s = 0; s < seqLen; s++)
                    {
                        var e = MathF.Exp(scores[s] - maxS);
                        scores[s] = e;
                        sumExp += e;
                    }
                    var invSum = 1f / sumExp;
                    var ctxOff = t * H + hBase;
                    Array.Clear(ctx, ctxOff, headDim);
                    for (var s = 0; s < seqLen; s++)
                    {
                        var w = scores[s] * invSum;
                        var vOff = s * H + hBase;
                        AddScaled(ctx, ctxOff, v, vOff, w, headDim);
                    }
                }
            }
            if (useParallel) Parallel.For(0, heads, ComputeHead);
            else for (var head = 0; head < heads; head++) ComputeHead(head);

            // Attention Output Projection + Residual + LayerNorm -> FFN (256 -> 1024 -> 256) + Residual + LayerNorm
            void FinishToken(int t)
            {
                var off = t * H;
                var iOff = t * I;
                LinearRow(ctx, off, lw.Ow, lw.Ob, attnOut, off, H, H);
                for (var c = 0; c < H; c++) attnOut[off + c] += h[off + c];
                ApplyLayerNormInPlace(attnOut, off, H, lw.AttnLnW, lw.AttnLnB, _lnEps);

                LinearRow(attnOut, off, lw.InterW, lw.InterB, ffnInter, iOff, H, I);
                ApplyGeluInPlace(ffnInter, iOff, I);

                LinearRow(ffnInter, iOff, lw.OutW, lw.OutB, nextH, off, I, H);
                for (var c = 0; c < H; c++) nextH[off + c] += attnOut[off + c];
                ApplyLayerNormInPlace(nextH, off, H, lw.OutLnW, lw.OutLnB, _lnEps);
            }
            if (useParallel) Parallel.For(0, seqLen, FinishToken);
            else for (var t = 0; t < seqLen; t++) FinishToken(t);

            (h, nextH) = (nextH, h);
        }

        // 3. Token 发射分数 + CRF Viterbi 解码（去掉首尾 [CLS]/[SEP]）
        var emissions = new float[seqLen * _numTags];
        for (var t = 0; t < seqLen; t++)
            LinearRow(h, t * H, _tagHeadW, _tagHeadB, emissions, t * _numTags, H, _numTags);

        var fullPath = ViterbiDecode(emissions, seqLen);
        var charPath = new int[charLen];
        Array.Copy(fullPath, 1, charPath, 0, charLen);
        var entities = DecodeEntities(rawText, charPath, charLen);

        // 4. [CLS] 向量做句级可操作概率 + 7 类通知分类
        var actLogit = _actHeadB + Dot(h, 0, _actHeadW, 0, H);
        var actProb = 1f / (1f + MathF.Exp(-Math.Clamp(actLogit, -20f, 20f)));

        var bestCat = 0;
        var bestCatScore = float.NegativeInfinity;
        for (var c = 0; c < _numCats; c++)
        {
            var score = _catHeadB[c] + Dot(h, 0, _catHeadW, c * H, H);
            if (score > bestCatScore)
            {
                bestCatScore = score;
                bestCat = c;
            }
        }

        return new NeuralTagResult
        {
            Entities = entities,
            ActionableProbability = actProb,
            CategoryIndex = bestCat,
            CategoryLabel = (uint)bestCat < (uint)CategoryNames.Length ? CategoryNames[bestCat] : CategoryNames[0],
        };
    }

    // ==================== UTNR v1: IDCNN + CRF（向后兼容） ====================

    private NeuralTagResult PredictIdCnnV1(string rawText)
    {
        var len = Math.Min(rawText.Length, _maxSeqLen);
        var inDim = _embDim + _charFeatDim;
        var H = HiddenDim;

        var h = new float[len * H];
        var nextH = new float[len * H];
        var inBuf = new float[inDim];

        for (var t = 0; t < len; t++)
        {
            var ch = rawText[t];
            var id = _vocab.TryGetValue(ch, out var found) ? found : 1;
            Array.Copy(_v1Embedding!, id * _embDim, inBuf, 0, _embDim);
            FillCharTypeFeatures(ch, inBuf, _embDim);

            var hOff = t * H;
            LinearRow(inBuf, 0, _v1InProjW!, _v1InProjB!, h, hOff, inDim, H);
            ApplyLayerNormInPlace(h, hOff, H, _v1InLnW!, _v1InLnB!, _lnEps);
            ApplyGeluInPlace(h, hOff, H);
        }

        for (var l = 0; l < NumLayers; l++)
        {
            var d = _dilations![l];
            var kSize = _kernels![l];
            var halfK = kSize / 2;
            var taps = _v1ConvWTaps![l];
            var bias = _v1ConvB![l];
            var lnW = _v1LnW![l];
            var lnB = _v1LnB![l];

            for (var t = 0; t < len; t++)
            {
                var outOff = t * H;
                Array.Copy(bias, 0, nextH, outOff, H);
                for (var k = 0; k < kSize; k++)
                {
                    var srcT = t + (k - halfK) * d;
                    if ((uint)srcT >= (uint)len) continue;
                    var srcOff = srcT * H;
                    var wTap = taps[k];
                    for (var oc = 0; oc < H; oc++)
                        nextH[outOff + oc] += Dot(h, srcOff, wTap, oc * H, H);
                }

                ApplyGeluInPlace(nextH, outOff, H);
                for (var c = 0; c < H; c++) nextH[outOff + c] += h[outOff + c];
                ApplyLayerNormInPlace(nextH, outOff, H, lnW, lnB, _lnEps);
            }
            (h, nextH) = (nextH, h);
        }

        var emissions = new float[len * _numTags];
        for (var t = 0; t < len; t++)
            LinearRow(h, t * H, _tagHeadW, _tagHeadB, emissions, t * _numTags, H, _numTags);

        var path = ViterbiDecode(emissions, len);
        var entities = DecodeEntities(rawText, path, len);

        var pooled = new float[H * 2];
        for (var c = 0; c < H; c++) pooled[H + c] = float.NegativeInfinity;
        for (var t = 0; t < len; t++)
        {
            var hOff = t * H;
            for (var c = 0; c < H; c++)
            {
                var v = h[hOff + c];
                pooled[c] += v;
                if (v > pooled[H + c]) pooled[H + c] = v;
            }
        }
        var invLen = 1f / len;
        for (var c = 0; c < H; c++) pooled[c] *= invLen;

        var actLogit = _actHeadB + Dot(pooled, 0, _actHeadW, 0, H * 2);
        var actProb = 1f / (1f + MathF.Exp(-Math.Clamp(actLogit, -20f, 20f)));

        var bestCat = 0;
        var bestCatScore = float.NegativeInfinity;
        for (var c = 0; c < _numCats; c++)
        {
            var score = _catHeadB[c] + Dot(pooled, 0, _catHeadW, c * H * 2, H * 2);
            if (score > bestCatScore)
            {
                bestCatScore = score;
                bestCat = c;
            }
        }

        return new NeuralTagResult
        {
            Entities = entities,
            ActionableProbability = actProb,
            CategoryIndex = bestCat,
            CategoryLabel = (uint)bestCat < (uint)CategoryNames.Length ? CategoryNames[bestCat] : CategoryNames[0],
        };
    }

    // ==================== 共享数值计算与解码原语 ====================

    private int[] ViterbiDecode(float[] emissions, int len)
    {
        var C = _numTags;
        var prevScore = new float[C];
        var curScore = new float[C];
        var backPointers = new int[len * C];

        for (var c = 0; c < C; c++)
            prevScore[c] = _crfStart[c] + emissions[c];

        for (var t = 1; t < len; t++)
        {
            var eOff = t * C;
            var bpOff = t * C;
            for (var nextTag = 0; nextTag < C; nextTag++)
            {
                var bestVal = float.NegativeInfinity;
                var bestPrev = 0;
                for (var prevTag = 0; prevTag < C; prevTag++)
                {
                    var cand = prevScore[prevTag] + _crfTrans[prevTag * C + nextTag];
                    if (cand > bestVal)
                    {
                        bestVal = cand;
                        bestPrev = prevTag;
                    }
                }
                curScore[nextTag] = bestVal + emissions[eOff + nextTag];
                backPointers[bpOff + nextTag] = bestPrev;
            }
            (prevScore, curScore) = (curScore, prevScore);
        }

        var bestLast = 0;
        var bestFinal = float.NegativeInfinity;
        for (var c = 0; c < C; c++)
        {
            var s = prevScore[c] + _crfEnd[c];
            if (s > bestFinal)
            {
                bestFinal = s;
                bestLast = c;
            }
        }

        var path = new int[len];
        path[len - 1] = bestLast;
        for (var t = len - 1; t >= 1; t--)
            path[t - 1] = backPointers[t * C + path[t]];
        return path;
    }

    private static List<NeuralEntitySpan> DecodeEntities(string text, int[] path, int len)
    {
        var list = new List<NeuralEntitySpan>();
        string? curLbl = null;
        var curStart = -1;

        void Flush(int end)
        {
            if (curLbl is null || curStart < 0 || end <= curStart) return;
            var s = curStart;
            var e = end;
            while (s < e && char.IsWhiteSpace(text[s])) s++;
            while (e > s && char.IsWhiteSpace(text[e - 1])) e--;
            if (e > s)
                list.Add(new NeuralEntitySpan(s, e - s, curLbl, text[s..e]));
            curLbl = null;
            curStart = -1;
        }

        for (var i = 0; i < len; i++)
        {
            var tag = TagNames[path[i]];
            if (tag.StartsWith("B-", StringComparison.Ordinal))
            {
                Flush(i);
                curLbl = tag[2..];
                curStart = i;
            }
            else if (tag.StartsWith("I-", StringComparison.Ordinal))
            {
                var lbl = tag[2..];
                if (curLbl != lbl)
                {
                    Flush(i);
                    curLbl = lbl;
                    curStart = i;
                }
            }
            else
            {
                Flush(i);
            }
        }
        Flush(len);
        return list;
    }

    private static void LinearRow(
        float[] input, int inOff,
        float[] weight, float[] bias,
        float[] output, int outOff,
        int inDim, int outDim)
    {
        for (var oc = 0; oc < outDim; oc++)
            output[outOff + oc] = bias[oc] + Dot(input, inOff, weight, oc * inDim, inDim);
    }

    private static void AddScaled(float[] dst, int dstOff, float[] src, int srcOff, float scale, int len)
    {
        var i = 0;
        if (Vector.IsHardwareAccelerated && len >= Vector<float>.Count)
        {
            var vScale = new Vector<float>(scale);
            var vecCount = Vector<float>.Count;
            var limit = len - vecCount;
            for (; i <= limit; i += vecCount)
            {
                var vd = new Vector<float>(dst, dstOff + i);
                var vs = new Vector<float>(src, srcOff + i);
                (vd + vs * vScale).CopyTo(dst, dstOff + i);
            }
        }
        for (; i < len; i++)
            dst[dstOff + i] += src[srcOff + i] * scale;
    }

    private static float Dot(float[] a, int aOff, float[] b, int bOff, int len)
    {
        var i = 0;
        var acc = 0f;
        if (Vector.IsHardwareAccelerated && len >= Vector<float>.Count)
        {
            var vSum = Vector<float>.Zero;
            var vecCount = Vector<float>.Count;
            var limit = len - vecCount;
            for (; i <= limit; i += vecCount)
            {
                var va = new Vector<float>(a, aOff + i);
                var vb = new Vector<float>(b, bOff + i);
                vSum += va * vb;
            }
            acc = Vector.Sum(vSum);
        }
        for (; i < len; i++)
            acc += a[aOff + i] * b[bOff + i];
        return acc;
    }

    private static void ApplyLayerNormInPlace(float[] data, int offset, int len, float[] gamma, float[] beta, float eps)
    {
        var mean = 0f;
        for (var i = 0; i < len; i++) mean += data[offset + i];
        mean /= len;

        var varSum = 0f;
        for (var i = 0; i < len; i++)
        {
            var diff = data[offset + i] - mean;
            varSum += diff * diff;
        }
        var invStd = 1f / MathF.Sqrt(varSum / len + eps);
        for (var i = 0; i < len; i++)
            data[offset + i] = (data[offset + i] - mean) * invStd * gamma[i] + beta[i];
    }

    private static void ApplyGeluInPlace(float[] data, int offset, int len)
    {
        const float InvSqrt2 = 0.7071067811865475f;
        for (var i = 0; i < len; i++)
        {
            var x = data[offset + i];
            data[offset + i] = 0.5f * x * (1f + ErfApprox(x * InvSqrt2));
        }
    }

    private static float ErfApprox(float x)
    {
        var sign = x < 0f ? -1f : 1f;
        var ax = MathF.Abs(x);
        var t = 1f / (1f + 0.3275911f * ax);
        var y = 1f - (((((1.061405429f * t - 1.453152027f) * t + 1.421413741f) * t - 0.284496736f) * t + 0.254829592f) * t)
            * MathF.Exp(-ax * ax);
        return sign * y;
    }

    private static void FillCharTypeFeatures(char ch, float[] dst, int offset)
    {
        var isDigit = ch is >= '0' and <= '9';
        var isUpper = ch is >= 'A' and <= 'Z';
        var isLower = ch is >= 'a' and <= 'z';
        var isCjk = ch is >= '\u4E00' and <= '\u9FFF';
        var isNewline = ch is '\n' or '\r';
        var isSpace = !isNewline && char.IsWhiteSpace(ch);
        var isColon = ch is ':' or '：';
        var isPunct = !isDigit && !isUpper && !isLower && !isCjk && !isNewline && !isSpace && !isColon;

        dst[offset + 0] = isDigit ? 1f : 0f;
        dst[offset + 1] = isUpper ? 1f : 0f;
        dst[offset + 2] = isLower ? 1f : 0f;
        dst[offset + 3] = isCjk ? 1f : 0f;
        dst[offset + 4] = isSpace ? 1f : 0f;
        dst[offset + 5] = isNewline ? 1f : 0f;
        dst[offset + 6] = isColon ? 1f : 0f;
        dst[offset + 7] = isPunct ? 1f : 0f;
    }

    private static float[] ReadPerRowInt8Dequantized(BinaryReader br)
    {
        var rows = checked((int)br.ReadUInt32());
        var cols = checked((int)br.ReadUInt32());
        var scales = new float[rows];
        for (var r = 0; r < rows; r++)
            scales[r] = br.ReadSingle();

        var count = checked(rows * cols);
        var bytes = br.ReadBytes(count);
        if (bytes.Length != count)
            throw new EndOfStreamException("Unexpected EOF while reading per-row INT8 matrix.");

        var result = new float[count];
        for (var r = 0; r < rows; r++)
        {
            var scale = scales[r];
            var rowOff = r * cols;
            for (var c = 0; c < cols; c++)
                result[rowOff + c] = unchecked((sbyte)bytes[rowOff + c]) * scale;
        }
        return result;
    }

    private static float[] ReadTensorInt8Dequantized(BinaryReader br)
    {
        var scale = br.ReadSingle();
        var count = checked((int)br.ReadUInt32());
        var bytes = br.ReadBytes(count);
        if (bytes.Length != count)
            throw new EndOfStreamException("Unexpected EOF while reading INT8 tensor.");
        var result = new float[count];
        for (var i = 0; i < count; i++)
            result[i] = unchecked((sbyte)bytes[i]) * scale;
        return result;
    }

    private static float[] ReadFp32(BinaryReader br)
    {
        var count = checked((int)br.ReadUInt32());
        var result = new float[count];
        for (var i = 0; i < count; i++)
            result[i] = br.ReadSingle();
        return result;
    }
}
