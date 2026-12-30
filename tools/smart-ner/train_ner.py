#!/usr/bin/env python3
"""
训练超轻量中文校园微信群通知 IDCNN + CRF + 分类双头神经网络，
并导出为纯 C# 零依赖二进制权重包 `UniversityTodos.Core/Assets/smart_ner_v1.utner`（约 300~500 KB）。
"""

import json
import math
import os
import struct
import time
from collections import Counter
from typing import Dict, List, Tuple

import numpy as np
import torch
import torch.nn as nn
import torch.nn.functional as F
from torch.utils.data import DataLoader, Dataset

NUM_TAGS = 7
NUM_CATS = 7
CHAR_FEAT_DIM = 8
MAX_SEQ_LEN = 384
EMB_DIM = 80
HIDDEN_DIM = 144
DILATIONS = [1, 2, 4, 8, 2]
KERNELS = [3, 3, 3, 3, 3]

ID2TAG = ["O", "B-TITLE", "I-TITLE", "B-LOC", "I-LOC", "B-TIME", "I-TIME"]
ID2CAT = ["群通知", "会议", "讲座", "作业", "考试", "实验", "志愿"]


def char_type_features(ch: str) -> List[float]:
    code = ord(ch)
    is_digit = 1.0 if ("0" <= ch <= "9") else 0.0
    is_upper = 1.0 if ("A" <= ch <= "Z") else 0.0
    is_lower = 1.0 if ("a" <= ch <= "z") else 0.0
    is_cjk = 1.0 if (0x4E00 <= code <= 0x9FFF) else 0.0
    is_newline = 1.0 if ch in ("\n", "\r") else 0.0
    is_space = 1.0 if (ch.isspace() and not is_newline) else 0.0
    is_colon = 1.0 if ch in (":", "：") else 0.0
    is_punct = 1.0 if (not is_digit and not is_upper and not is_lower and not is_cjk and not is_newline and not is_space and not is_colon) else 0.0
    return [is_digit, is_upper, is_lower, is_cjk, is_space, is_newline, is_colon, is_punct]


class NerDataset(Dataset):
    def __init__(self, rows: List[dict], vocab: Dict[str, int]):
        self.samples = []
        for r in rows:
            text = r["text"][:MAX_SEQ_LEN]
            tags = r["tags"][:MAX_SEQ_LEN]
            ids = [vocab.get(ch, 1) for ch in text]
            feats = [char_type_features(ch) for ch in text]
            self.samples.append((ids, feats, tags, int(r["actionable"]), int(r["category"]), text))

    def __len__(self):
        return len(self.samples)

    def __getitem__(self, idx):
        return self.samples[idx]


def collate_batch(batch):
    max_len = max(len(x[0]) for x in batch)
    bsz = len(batch)
    ids = torch.zeros((bsz, max_len), dtype=torch.long)
    feats = torch.zeros((bsz, max_len, CHAR_FEAT_DIM), dtype=torch.float32)
    tags = torch.zeros((bsz, max_len), dtype=torch.long)
    mask = torch.zeros((bsz, max_len), dtype=torch.bool)
    act = torch.zeros(bsz, dtype=torch.float32)
    cat = torch.zeros(bsz, dtype=torch.long)
    texts = []
    for i, (x_ids, x_feats, x_tags, x_act, x_cat, txt) in enumerate(batch):
        n = len(x_ids)
        ids[i, :n] = torch.tensor(x_ids, dtype=torch.long)
        feats[i, :n] = torch.tensor(x_feats, dtype=torch.float32)
        tags[i, :n] = torch.tensor(x_tags, dtype=torch.long)
        mask[i, :n] = True
        act[i] = float(x_act)
        cat[i] = x_cat
        texts.append(txt)
    return ids, feats, tags, mask, act, cat, texts


class LinearChainCRF(nn.Module):
    def __init__(self, num_tags: int):
        super().__init__()
        self.num_tags = num_tags
        self.start_trans = nn.Parameter(torch.zeros(num_tags))
        self.end_trans = nn.Parameter(torch.zeros(num_tags))
        self.transitions = nn.Parameter(torch.zeros(num_tags, num_tags))

        # 温和先验：惩罚非法 BIO 跳转（O -> I-X, B-X -> I-Y）
        with torch.no_grad():
            for i_tag, b_tag in [(2, 1), (4, 3), (6, 5)]:
                self.start_trans[i_tag] = -2.0
                for prev in range(num_tags):
                    if prev not in (b_tag, i_tag):
                        self.transitions[prev, i_tag] = -2.0

    def neg_log_likelihood(self, emissions: torch.Tensor, tags: torch.Tensor, mask: torch.Tensor) -> torch.Tensor:
        # emissions: [B, T, C], tags: [B, T], mask: [B, T]
        gold = self._gold_score(emissions, tags, mask)
        log_z = self._log_partition(emissions, mask)
        return (log_z - gold).mean()

    def _gold_score(self, emissions: torch.Tensor, tags: torch.Tensor, mask: torch.Tensor) -> torch.Tensor:
        bsz, seq_len, _ = emissions.shape
        score = self.start_trans[tags[:, 0]] + emissions[torch.arange(bsz, device=emissions.device), 0, tags[:, 0]]
        for t in range(1, seq_len):
            m = mask[:, t].float()
            emit = emissions[torch.arange(bsz, device=emissions.device), t, tags[:, t]]
            trans = self.transitions[tags[:, t - 1], tags[:, t]]
            score = score + (emit + trans) * m
        last_idx = mask.long().sum(dim=1) - 1
        last_tags = tags[torch.arange(bsz, device=emissions.device), last_idx]
        score = score + self.end_trans[last_tags]
        return score

    def _log_partition(self, emissions: torch.Tensor, mask: torch.Tensor) -> torch.Tensor:
        bsz, seq_len, num_tags = emissions.shape
        alpha = self.start_trans.unsqueeze(0) + emissions[:, 0]  # [B, C]
        for t in range(1, seq_len):
            emit = emissions[:, t].unsqueeze(1)  # [B, 1, C]
            trans = self.transitions.unsqueeze(0)  # [1, C, C]
            next_alpha = torch.logsumexp(alpha.unsqueeze(2) + trans + emit, dim=1)  # [B, C]
            m = mask[:, t].unsqueeze(1)
            alpha = torch.where(m, next_alpha, alpha)
        alpha = alpha + self.end_trans.unsqueeze(0)
        return torch.logsumexp(alpha, dim=1)

    @torch.no_grad()
    def decode(self, emissions: torch.Tensor, mask: torch.Tensor) -> List[List[int]]:
        bsz, seq_len, num_tags = emissions.shape
        score = self.start_trans.unsqueeze(0) + emissions[:, 0]
        history = []
        for t in range(1, seq_len):
            broadcast_score = score.unsqueeze(2) + self.transitions.unsqueeze(0)  # [B, C, C]
            best_score, best_tag = broadcast_score.max(dim=1)  # [B, C]
            next_score = best_score + emissions[:, t]
            m = mask[:, t].unsqueeze(1)
            score = torch.where(m, next_score, score)
            history.append(best_tag)

        score = score + self.end_trans.unsqueeze(0)
        lengths = mask.long().sum(dim=1).tolist()
        paths = []
        for b in range(bsz):
            seq_l = lengths[b]
            best_last = int(score[b].argmax().item())
            path = [best_last]
            for t in range(seq_l - 2, -1, -1):
                best_last = int(history[t][b, best_last].item())
                path.append(best_last)
            path.reverse()
            paths.append(path)
        return paths


class SmartCampusIdCnnCrf(nn.Module):
    def __init__(self, vocab_size: int):
        super().__init__()
        self.vocab_size = vocab_size
        self.embedding = nn.Embedding(vocab_size, EMB_DIM, padding_idx=0)
        self.in_proj = nn.Linear(EMB_DIM + CHAR_FEAT_DIM, HIDDEN_DIM)
        self.in_ln = nn.LayerNorm(HIDDEN_DIM)

        self.convs = nn.ModuleList([
            nn.Conv1d(HIDDEN_DIM, HIDDEN_DIM, kernel_size=k, padding=d, dilation=d)
            for k, d in zip(KERNELS, DILATIONS)
        ])
        self.lns = nn.ModuleList([nn.LayerNorm(HIDDEN_DIM) for _ in DILATIONS])
        self.dropout = nn.Dropout(0.15)

        self.tag_head = nn.Linear(HIDDEN_DIM, NUM_TAGS)
        self.crf = LinearChainCRF(NUM_TAGS)

        self.act_head = nn.Linear(HIDDEN_DIM * 2, 1)
        self.cat_head = nn.Linear(HIDDEN_DIM * 2, NUM_CATS)

    def encode(self, ids: torch.Tensor, feats: torch.Tensor, mask: torch.Tensor) -> torch.Tensor:
        emb = self.embedding(ids)
        x = torch.cat([emb, feats], dim=-1)
        h = F.gelu(self.in_ln(self.in_proj(x)))
        h = self.dropout(h)

        m_float = mask.unsqueeze(-1).float()
        h = h * m_float

        for conv, ln in zip(self.convs, self.lns):
            y = conv(h.transpose(1, 2)).transpose(1, 2)
            y = F.gelu(y)
            y = self.dropout(y)
            h = ln(h + y) * m_float
        return h

    def forward(self, ids: torch.Tensor, feats: torch.Tensor, mask: torch.Tensor):
        h = self.encode(ids, feats, mask)
        emissions = self.tag_head(h)

        lengths = mask.float().sum(dim=1, keepdim=True).clamp(min=1.0)
        mean_pool = h.sum(dim=1) / lengths
        h_for_max = h.masked_fill(~mask.unsqueeze(-1), -1e9)
        max_pool = h_for_max.max(dim=1).values
        pooled = torch.cat([mean_pool, max_pool], dim=-1)

        act_logit = self.act_head(pooled).squeeze(-1)
        cat_logits = self.cat_head(pooled)
        return emissions, act_logit, cat_logits


def extract_entities(tags: List[int]) -> List[Tuple[int, int, str]]:
    entities = []
    cur_lbl = None
    cur_start = -1
    for i, tid in enumerate(tags):
        name = ID2TAG[tid]
        if name.startswith("B-"):
            if cur_lbl is not None:
                entities.append((cur_start, i, cur_lbl))
            cur_lbl = name[2:]
            cur_start = i
        elif name.startswith("I-"):
            lbl = name[2:]
            if cur_lbl != lbl:
                if cur_lbl is not None:
                    entities.append((cur_start, i, cur_lbl))
                cur_lbl = lbl
                cur_start = i
        else:
            if cur_lbl is not None:
                entities.append((cur_start, i, cur_lbl))
                cur_lbl = None
    if cur_lbl is not None:
        entities.append((cur_start, len(tags), cur_lbl))
    return entities


@torch.no_grad()
def evaluate(model: SmartCampusIdCnnCrf, loader: DataLoader, device: torch.device) -> dict:
    model.eval()
    tp = Counter()
    fp = Counter()
    fn = Counter()
    act_correct = 0
    cat_correct = 0
    cat_total = 0
    total = 0

    for ids, feats, tags, mask, act, cat, _ in loader:
        ids, feats, tags, mask, act, cat = (
            ids.to(device), feats.to(device), tags.to(device), mask.to(device), act.to(device), cat.to(device)
        )
        emissions, act_logit, cat_logits = model(ids, feats, mask)
        pred_paths = model.crf.decode(emissions, mask)
        pred_act = (torch.sigmoid(act_logit) >= 0.5).long()
        pred_cat = cat_logits.argmax(dim=-1)

        lengths = mask.long().sum(dim=1).tolist()
        for b, seq_l in enumerate(lengths):
            gold_ents = set(extract_entities(tags[b, :seq_l].tolist()))
            pred_ents = set(extract_entities(pred_paths[b]))
            for e in pred_ents:
                if e in gold_ents:
                    tp[e[2]] += 1
                else:
                    fp[e[2]] += 1
            for e in gold_ents:
                if e not in pred_ents:
                    fn[e[2]] += 1

            total += 1
            if int(pred_act[b].item()) == int(act[b].item()):
                act_correct += 1
            if int(act[b].item()) == 1:
                cat_total += 1
                if int(pred_cat[b].item()) == int(cat[b].item()):
                    cat_correct += 1

    metrics = {}
    all_tp = sum(tp.values())
    all_fp = sum(fp.values())
    all_fn = sum(fn.values())
    for lbl in ["TITLE", "LOC", "TIME"]:
        p = tp[lbl] / max(1, tp[lbl] + fp[lbl])
        r = tp[lbl] / max(1, tp[lbl] + fn[lbl])
        metrics[lbl] = 2 * p * r / max(1e-9, p + r)
    p_all = all_tp / max(1, all_tp + all_fp)
    r_all = all_tp / max(1, all_tp + all_fn)
    metrics["F1"] = 2 * p_all * r_all / max(1e-9, p_all + r_all)
    metrics["ACT"] = act_correct / max(1, total)
    metrics["CAT"] = cat_correct / max(1, cat_total)
    return metrics


def write_int8_tensor(f, tensor: torch.Tensor):
    arr = tensor.detach().cpu().float().numpy()
    max_abs = float(np.max(np.abs(arr))) if arr.size > 0 else 0.0
    scale = max_abs / 127.0 if max_abs > 1e-8 else 1.0
    q = np.clip(np.round(arr / scale), -127, 127).astype(np.int8)
    f.write(struct.pack("<fI", scale, q.size))
    f.write(q.tobytes())


def write_fp32_tensor(f, tensor: torch.Tensor):
    arr = tensor.detach().cpu().float().numpy().astype("<f4")
    f.write(struct.pack("<I", arr.size))
    f.write(arr.tobytes())


def export_utner(model: SmartCampusIdCnnCrf, vocab: Dict[str, int], out_path: str):
    model.eval()
    os.makedirs(os.path.dirname(out_path), exist_ok=True)
    id2code = [0] * len(vocab)
    for ch, idx in vocab.items():
        if idx == 0:
            id2code[idx] = 0
        elif idx == 1:
            id2code[idx] = 0xFFFF
        else:
            id2code[idx] = ord(ch)

    with open(out_path, "wb") as f:
        f.write(b"UTNR")
        f.write(struct.pack("<I", 1))
        f.write(struct.pack(
            "<8i",
            len(vocab),
            EMB_DIM,
            CHAR_FEAT_DIM,
            HIDDEN_DIM,
            len(DILATIONS),
            NUM_TAGS,
            NUM_CATS,
            MAX_SEQ_LEN,
        ))
        for d in DILATIONS:
            f.write(struct.pack("<i", d))
        for k in KERNELS:
            f.write(struct.pack("<i", k))
        for code in id2code:
            f.write(struct.pack("<H", code))

        # 大矩阵：INT8 对称量化（极小体积、近乎无损）
        write_int8_tensor(f, model.embedding.weight)       # [V, EMB_DIM]
        write_int8_tensor(f, model.in_proj.weight)         # [H, EMB_DIM + CHAR_FEAT_DIM]
        write_fp32_tensor(f, model.in_proj.bias)           # [H]
        write_fp32_tensor(f, model.in_ln.weight)           # [H]
        write_fp32_tensor(f, model.in_ln.bias)             # [H]

        for conv, ln in zip(model.convs, model.lns):
            write_int8_tensor(f, conv.weight)              # [H, H, K]
            write_fp32_tensor(f, conv.bias)                # [H]
            write_fp32_tensor(f, ln.weight)                # [H]
            write_fp32_tensor(f, ln.bias)                  # [H]

        # 输出头与 CRF 参数体积很小，直接保存 FP32 保精度
        write_fp32_tensor(f, model.tag_head.weight)        # [NUM_TAGS, H]
        write_fp32_tensor(f, model.tag_head.bias)          # [NUM_TAGS]
        write_fp32_tensor(f, model.crf.start_trans)        # [NUM_TAGS]
        write_fp32_tensor(f, model.crf.end_trans)          # [NUM_TAGS]
        write_fp32_tensor(f, model.crf.transitions)        # [NUM_TAGS, NUM_TAGS]

        write_fp32_tensor(f, model.act_head.weight)        # [1, 2*H]
        write_fp32_tensor(f, model.act_head.bias)          # [1]
        write_fp32_tensor(f, model.cat_head.weight)        # [NUM_CATS, 2*H]
        write_fp32_tensor(f, model.cat_head.bias)          # [NUM_CATS]

    size_kb = os.path.getsize(out_path) / 1024.0
    print(f"Exported {out_path} ({size_kb:.1f} KB)")


@torch.no_grad()
def demo_samples(model: SmartCampusIdCnnCrf, vocab: Dict[str, int], device: torch.device):
    samples = [
        "以上是报名了11月24日 启程·以赛赋能·预见未来讲座名单，请提前 10 分钟入场并现场签到，遵守会场秩序；\n讲座时间：11月24日19：00\n讲座地点：博文楼E306",
        "为保障转专业同学宿舍搬迁工作顺利进行，现招募搬宿舍志愿者。\n报名时间：1月8日上午\n服务内容：协助转专业同学搬运行李、整理物品，配合完成宿舍搬迁相关工作。",
        "2班明天上午8点半去实验楼420补实验四",
        "3班10点去实验楼420补实验四，做完实验的同学回到实验楼505继续实践教学活动[抱拳]",
        "@所有人 各位同学，下周三下午3-4节在崇德楼B305进行数字信号处理随堂测验，请带好学生证和计算器",
        "通知：大创项目中期答辩改到1月6日19:00-21:00，腾讯会议 882-319-406，请各组提前上传PPT",
        "亲爱的同学们，中国近现代史教研室将于下周六11月28日8：00-18：00组织前往位于中山的中山市博物馆和孙中山故居进行实践研学。",
        "🎓 【升学讲座】重磅来袭！一战成硕，从这场讲座开始！\n\n📅 时间：11月12日（周四）16:00\n📍 地点：博文楼D406\n🎯 主题：考研留学最新形势数据分析与名校规划",
        "各位同学：\n现将第四届全国大学生职业规划大赛我院相关安排通知给大家，请认真阅读、按要求完成：\n一、全员线上报名，11月10日截止",
        "@所有人 形式与政策笔记，大家以word的形式发给我，word文件以学号+姓名命名\n提交时间：9月25号（星期天）23点前",
        "收到谢谢老师[抱拳]",
        "周末有没有一起拼车去高铁站的",
    ]
    model.eval()
    print("\n=== Live Demo Inference ===")
    for text in samples:
        ids = torch.tensor([[vocab.get(ch, 1) for ch in text[:MAX_SEQ_LEN]]], dtype=torch.long, device=device)
        feats = torch.tensor([[char_type_features(ch) for ch in text[:MAX_SEQ_LEN]]], dtype=torch.float32, device=device)
        mask = torch.ones((1, ids.shape[1]), dtype=torch.bool, device=device)
        emissions, act_logit, cat_logits = model(ids, feats, mask)
        path = model.crf.decode(emissions, mask)[0]
        ents = extract_entities(path)
        act_p = float(torch.sigmoid(act_logit[0]).item())
        cat_name = ID2CAT[int(cat_logits[0].argmax().item())]
        pretty = [(lbl, text[s:e]) for s, e, lbl in ents]
        print(f"TEXT : {text.replace(chr(10), ' / ')}")
        print(f"  -> act={act_p:.3f} cat={cat_name} ents={pretty}")


def main():
    torch.manual_seed(42)
    np.random.seed(42)
    base_dir = os.path.dirname(__file__)
    data_dir = os.path.join(base_dir, "data")
    with open(os.path.join(data_dir, "train.jsonl"), "r", encoding="utf-8") as f:
        train_rows = [json.loads(line) for line in f if line.strip()]
    with open(os.path.join(data_dir, "val.jsonl"), "r", encoding="utf-8") as f:
        val_rows = [json.loads(line) for line in f if line.strip()]

    # 构建紧凑字符词表（覆盖训练语料 + 常用数字字母标点，控制在 ~2500 以内）
    counter = Counter()
    for r in train_rows:
        counter.update(r["text"])
    vocab: Dict[str, int] = {"<PAD>": 0, "<UNK>": 1}
    for ch, cnt in counter.most_common():
        if cnt >= 2 and ord(ch) < 0xFFFF and ch not in vocab:
            vocab[ch] = len(vocab)
    print(f"Vocab size: {len(vocab)}")

    train_ds = NerDataset(train_rows, vocab)
    val_ds = NerDataset(val_rows, vocab)
    train_loader = DataLoader(train_ds, batch_size=128, shuffle=True, collate_fn=collate_batch)
    val_loader = DataLoader(val_ds, batch_size=256, shuffle=False, collate_fn=collate_batch)

    cpu_threads = max(4, (os.cpu_count() or 8))
    torch.set_num_threads(cpu_threads)
    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")
    model = SmartCampusIdCnnCrf(len(vocab)).to(device)
    param_count = sum(p.numel() for p in model.parameters())
    print(f"Device: {device} (threads={cpu_threads}), Params: {param_count:,}")

    optimizer = torch.optim.AdamW(model.parameters(), lr=3e-3, weight_decay=2e-4)
    epochs = 10
    scheduler = torch.optim.lr_scheduler.CosineAnnealingLR(optimizer, T_max=epochs)

    best_f1 = -1.0
    best_state = None
    t0 = time.time()
    for epoch in range(1, epochs + 1):
        model.train()
        total_loss = 0.0
        steps = 0
        for ids, feats, tags, mask, act, cat, _ in train_loader:
            ids, feats, tags, mask, act, cat = (
                ids.to(device), feats.to(device), tags.to(device), mask.to(device), act.to(device), cat.to(device)
            )
            # 随机 <UNK> 掩码（15%）：强迫模型依靠上下文边界与字符类型特征识别未见汉字/生僻词
            unk_drop = (torch.rand_like(ids.float()) < 0.15) & mask & (ids > 1)
            ids_in = torch.where(unk_drop, torch.ones_like(ids), ids)

            optimizer.zero_grad()
            emissions, act_logit, cat_logits = model(ids_in, feats, mask)
            crf_loss = model.crf.neg_log_likelihood(emissions, tags, mask)
            act_loss = F.binary_cross_entropy_with_logits(act_logit, act)
            pos_mask = act > 0.5
            cat_loss = F.cross_entropy(cat_logits[pos_mask], cat[pos_mask]) if pos_mask.any() else torch.tensor(0.0, device=device)
            loss = crf_loss + 2.0 * act_loss + 1.5 * cat_loss
            loss.backward()
            torch.nn.utils.clip_grad_norm_(model.parameters(), 5.0)
            optimizer.step()
            total_loss += float(loss.item())
            steps += 1
        scheduler.step()

        m = evaluate(model, val_loader, device)
        elapsed = time.time() - t0
        print(
            f"Epoch {epoch:02d}/{epochs} | loss={total_loss/steps:.3f} | "
            f"val F1={m['F1']:.4f} (TITLE={m['TITLE']:.4f}, LOC={m['LOC']:.4f}, TIME={m['TIME']:.4f}) | "
            f"ACT={m['ACT']:.4f} CAT={m['CAT']:.4f} | {elapsed:.1f}s"
        )
        if m["F1"] > best_f1:
            best_f1 = m["F1"]
            best_state = {k: v.detach().cpu().clone() for k, v in model.state_dict().items()}

    if best_state is not None:
        model.load_state_dict(best_state)

    out_path = os.path.abspath(os.path.join(base_dir, "..", "..", "UniversityTodos.Core", "Assets", "smart_ner_v1.utner"))
    export_utner(model, vocab, out_path)
    demo_samples(model, vocab, device)


if __name__ == "__main__":
    main()
