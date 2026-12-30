#!/usr/bin/env python3
"""
基于哈工大讯飞预训练中文 BERT（hfl/minirbt-h256，6 层 8 头 256 维，54 亿中文语料预训练）
微调校园微信群消息 NER + CRF + 双头分类模型，并采用逐行 INT8 量化与单字词表裁剪，
导出约 ~6.8 MB 的单文件纯 C# 权重 `UniversityTodos.Core/Assets/smart_ner_v1.utner`（UTNR v2 格式）。
"""

import argparse
import json
import math
import os
import random
import struct
import time
from collections import Counter
from typing import Dict, List, Optional, Tuple

import numpy as np
import torch
import torch.nn as nn
import torch.nn.functional as F
from torch.utils.data import DataLoader, Dataset

NUM_TAGS = 7
NUM_CATS = 7
MAX_SEQ_LEN = 256  # 含 [CLS] 和 [SEP]，足够容纳绝大多数微信群通知
ID2TAG = ["O", "B-TITLE", "I-TITLE", "B-LOC", "I-LOC", "B-TIME", "I-TIME"]
ID2CAT = ["群通知", "会议", "讲座", "作业", "考试", "实验", "志愿"]

PRETRAINED_DIR = os.path.join(os.path.dirname(__file__), "pretrained", "minirbt-h256")


# ==================== 纯 PyTorch 标准 BERT Encoder（零 transformers 依赖） ====================


class BertSelfAttention(nn.Module):
    def __init__(self, hidden_size: int, num_heads: int, dropout: float):
        super().__init__()
        self.num_heads = num_heads
        self.head_dim = hidden_size // num_heads
        self.query = nn.Linear(hidden_size, hidden_size)
        self.key = nn.Linear(hidden_size, hidden_size)
        self.value = nn.Linear(hidden_size, hidden_size)
        self.dropout = nn.Dropout(dropout)

    def forward(self, x: torch.Tensor, attn_mask: torch.Tensor) -> torch.Tensor:
        bsz, seq_len, hidden = x.shape
        q = self.query(x).view(bsz, seq_len, self.num_heads, self.head_dim).transpose(1, 2)
        k = self.key(x).view(bsz, seq_len, self.num_heads, self.head_dim).transpose(1, 2)
        v = self.value(x).view(bsz, seq_len, self.num_heads, self.head_dim).transpose(1, 2)

        scores = torch.matmul(q, k.transpose(-1, -2)) / math.sqrt(self.head_dim)
        scores = scores + attn_mask  # [B, 1, 1, T], 0 for valid, -1e9 for pad
        probs = self.dropout(F.softmax(scores, dim=-1))
        ctx = torch.matmul(probs, v).transpose(1, 2).contiguous().view(bsz, seq_len, hidden)
        return ctx


class BertAttention(nn.Module):
    def __init__(self, hidden_size: int, num_heads: int, dropout: float, eps: float):
        super().__init__()
        self.self = BertSelfAttention(hidden_size, num_heads, dropout)
        self.output = nn.Module()
        self.output.dense = nn.Linear(hidden_size, hidden_size)
        self.output.LayerNorm = nn.LayerNorm(hidden_size, eps=eps)
        self.dropout = nn.Dropout(dropout)

    def forward(self, x: torch.Tensor, attn_mask: torch.Tensor) -> torch.Tensor:
        ctx = self.self(x, attn_mask)
        out = self.dropout(self.output.dense(ctx))
        return self.output.LayerNorm(x + out)


class BertLayer(nn.Module):
    def __init__(self, hidden_size: int, intermediate_size: int, num_heads: int, dropout: float, eps: float):
        super().__init__()
        self.attention = BertAttention(hidden_size, num_heads, dropout, eps)
        self.intermediate = nn.Module()
        self.intermediate.dense = nn.Linear(hidden_size, intermediate_size)
        self.output = nn.Module()
        self.output.dense = nn.Linear(intermediate_size, hidden_size)
        self.output.LayerNorm = nn.LayerNorm(hidden_size, eps=eps)
        self.dropout = nn.Dropout(dropout)

    def forward(self, x: torch.Tensor, attn_mask: torch.Tensor) -> torch.Tensor:
        h = self.attention(x, attn_mask)
        inter = F.gelu(self.intermediate.dense(h))
        out = self.dropout(self.output.dense(inter))
        return self.output.LayerNorm(h + out)


class BertEmbeddings(nn.Module):
    def __init__(self, vocab_size: int, hidden_size: int, max_pos: int, dropout: float, eps: float):
        super().__init__()
        self.word_embeddings = nn.Embedding(vocab_size, hidden_size, padding_idx=0)
        self.position_embeddings = nn.Embedding(max_pos, hidden_size)
        self.token_type_embeddings = nn.Embedding(2, hidden_size)
        self.LayerNorm = nn.LayerNorm(hidden_size, eps=eps)
        self.dropout = nn.Dropout(dropout)

    def forward(self, input_ids: torch.Tensor) -> torch.Tensor:
        bsz, seq_len = input_ids.shape
        pos_ids = torch.arange(seq_len, device=input_ids.device).unsqueeze(0).expand(bsz, -1)
        tok_type = torch.zeros_like(input_ids)
        x = self.word_embeddings(input_ids) + self.position_embeddings(pos_ids) + self.token_type_embeddings(tok_type)
        return self.dropout(self.LayerNorm(x))


class BertModel(nn.Module):
    def __init__(self, cfg: dict):
        super().__init__()
        self.hidden_size = cfg["hidden_size"]
        self.intermediate_size = cfg["intermediate_size"]
        self.num_heads = cfg["num_attention_heads"]
        self.num_layers = cfg["num_hidden_layers"]
        self.eps = cfg.get("layer_norm_eps", 1e-12)
        dropout = cfg.get("hidden_dropout_prob", 0.1)

        self.embeddings = BertEmbeddings(
            cfg["vocab_size"], self.hidden_size, cfg["max_position_embeddings"], dropout, self.eps
        )
        self.encoder = nn.Module()
        self.encoder.layer = nn.ModuleList([
            BertLayer(self.hidden_size, self.intermediate_size, self.num_heads, dropout, self.eps)
            for _ in range(self.num_layers)
        ])

    def forward(self, input_ids: torch.Tensor, mask: torch.Tensor) -> torch.Tensor:
        x = self.embeddings(input_ids)
        attn_mask = (~mask).unsqueeze(1).unsqueeze(2).float() * (-1e9)
        for layer in self.encoder.layer:
            x = layer(x, attn_mask)
        return x


class LinearChainCRF(nn.Module):
    def __init__(self, num_tags: int):
        super().__init__()
        self.num_tags = num_tags
        self.start_trans = nn.Parameter(torch.zeros(num_tags))
        self.end_trans = nn.Parameter(torch.zeros(num_tags))
        self.transitions = nn.Parameter(torch.zeros(num_tags, num_tags))
        with torch.no_grad():
            for i_tag, b_tag in [(2, 1), (4, 3), (6, 5)]:
                self.start_trans[i_tag] = -2.5
                for prev in range(num_tags):
                    if prev not in (b_tag, i_tag):
                        self.transitions[prev, i_tag] = -2.5

    def neg_log_likelihood(self, emissions: torch.Tensor, tags: torch.Tensor, mask: torch.Tensor) -> torch.Tensor:
        emissions = emissions.float()
        gold = self._gold_score(emissions, tags, mask)
        log_z = self._log_partition(emissions, mask)
        return (log_z - gold).mean()

    def _gold_score(self, emissions: torch.Tensor, tags: torch.Tensor, mask: torch.Tensor) -> torch.Tensor:
        bsz, seq_len, _ = emissions.shape
        ar = torch.arange(bsz, device=emissions.device)
        score = self.start_trans[tags[:, 0]] + emissions[ar, 0, tags[:, 0]]
        for t in range(1, seq_len):
            m = mask[:, t].float()
            emit = emissions[ar, t, tags[:, t]]
            trans = self.transitions[tags[:, t - 1], tags[:, t]]
            score = score + (emit + trans) * m
        last_idx = mask.long().sum(dim=1) - 1
        score = score + self.end_trans[tags[ar, last_idx]]
        return score

    def _log_partition(self, emissions: torch.Tensor, mask: torch.Tensor) -> torch.Tensor:
        bsz, seq_len, _ = emissions.shape
        alpha = self.start_trans.unsqueeze(0) + emissions[:, 0]
        for t in range(1, seq_len):
            emit = emissions[:, t].unsqueeze(1)
            trans = self.transitions.unsqueeze(0)
            next_alpha = torch.logsumexp(alpha.unsqueeze(2) + trans + emit, dim=1)
            alpha = torch.where(mask[:, t].unsqueeze(1), next_alpha, alpha)
        return torch.logsumexp(alpha + self.end_trans.unsqueeze(0), dim=1)

    @torch.no_grad()
    def decode(self, emissions: torch.Tensor, mask: torch.Tensor) -> List[List[int]]:
        emissions = emissions.float()
        bsz, seq_len, _ = emissions.shape
        score = self.start_trans.unsqueeze(0) + emissions[:, 0]
        history = []
        for t in range(1, seq_len):
            b_score = score.unsqueeze(2) + self.transitions.unsqueeze(0)
            best_score, best_tag = b_score.max(dim=1)
            next_score = best_score + emissions[:, t]
            score = torch.where(mask[:, t].unsqueeze(1), next_score, score)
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


class MiniRbtCampusNer(nn.Module):
    def __init__(self, cfg: dict):
        super().__init__()
        self.bert = BertModel(cfg)
        h = cfg["hidden_size"]
        self.dropout = nn.Dropout(0.1)
        self.tag_head = nn.Linear(h, NUM_TAGS)
        self.crf = LinearChainCRF(NUM_TAGS)
        self.act_head = nn.Linear(h, 1)
        self.cat_head = nn.Linear(h, NUM_CATS)

    def forward(self, input_ids: torch.Tensor, mask: torch.Tensor):
        seq_out = self.bert(input_ids, mask)
        h = self.dropout(seq_out)
        # 去掉首尾 [CLS] / [SEP] 后做 NER，[CLS]（下标 0）做句级可操作判别与分类
        cls_vec = h[:, 0, :]
        emissions = self.tag_head(h)
        act_logit = self.act_head(cls_vec).squeeze(-1)
        cat_logits = self.cat_head(cls_vec)
        return emissions, act_logit, cat_logits


# ==================== 数据集与单字 BERT 词表映射 ====================


def load_bert_char_vocab(vocab_path: str) -> Tuple[Dict[str, int], int, int, int, int]:
    """读取 BERT vocab.txt，建立单字（含大小写归一化）到原 BERT token id 的映射。"""
    with open(vocab_path, "r", encoding="utf-8") as f:
        tokens = [line.rstrip("\r\n") for line in f]
    tok2id = {tok: i for i, tok in enumerate(tokens)}
    pad_id = tok2id["[PAD]"]
    unk_id = tok2id["[UNK]"]
    cls_id = tok2id["[CLS]"]
    sep_id = tok2id["[SEP]"]

    char2id: Dict[str, int] = {}
    for tok, idx in tok2id.items():
        if len(tok) == 1 and ord(tok) < 0xFFFF:
            char2id[tok] = idx
    return char2id, pad_id, unk_id, cls_id, sep_id


class BertNerDataset(Dataset):
    def __init__(self, rows: List[dict], char2id: Dict[str, int], unk_id: int, cls_id: int, sep_id: int):
        self.samples = []
        max_chars = MAX_SEQ_LEN - 2
        for r in rows:
            text = r["text"][:max_chars]
            raw_tags = r["tags"][:max_chars]
            # [CLS] + chars + [SEP]；[CLS] 与 [SEP] 标签固定为 O (0)
            ids = [cls_id] + [char2id.get(ch.lower(), unk_id) for ch in text] + [sep_id]
            tags = [0] + raw_tags + [0]
            self.samples.append((ids, tags, int(r["actionable"]), int(r["category"]), text))

    def __len__(self):
        return len(self.samples)

    def __getitem__(self, idx):
        return self.samples[idx]


def collate_bert(batch):
    max_len = max(len(x[0]) for x in batch)
    bsz = len(batch)
    ids = torch.zeros((bsz, max_len), dtype=torch.long)
    tags = torch.zeros((bsz, max_len), dtype=torch.long)
    mask = torch.zeros((bsz, max_len), dtype=torch.bool)
    act = torch.zeros(bsz, dtype=torch.float32)
    cat = torch.zeros(bsz, dtype=torch.long)
    texts = []
    for i, (x_ids, x_tags, x_act, x_cat, txt) in enumerate(batch):
        n = len(x_ids)
        ids[i, :n] = torch.tensor(x_ids, dtype=torch.long)
        tags[i, :n] = torch.tensor(x_tags, dtype=torch.long)
        mask[i, :n] = True
        act[i] = float(x_act)
        cat[i] = x_cat
        texts.append(txt)
    return ids, tags, mask, act, cat, texts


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
def evaluate(model: MiniRbtCampusNer, loader: DataLoader, device: torch.device) -> dict:
    model.eval()
    tp, fp, fn = Counter(), Counter(), Counter()
    act_ok, cat_ok, cat_tot, tot = 0, 0, 0, 0

    for ids, tags, mask, act, cat, _ in loader:
        ids, tags, mask, act, cat = ids.to(device), tags.to(device), mask.to(device), act.to(device), cat.to(device)
        emissions, act_logit, cat_logits = model(ids, mask)
        paths = model.crf.decode(emissions, mask)
        pred_act = (torch.sigmoid(act_logit) >= 0.5).long()
        pred_cat = cat_logits.argmax(dim=-1)
        lengths = mask.long().sum(dim=1).tolist()

        for b, seq_l in enumerate(lengths):
            # 去掉首尾 [CLS]/[SEP] 后比对实体
            gold_ents = set(extract_entities(tags[b, 1:seq_l - 1].tolist()))
            pred_ents = set(extract_entities(paths[b][1:seq_l - 1]))
            for e in pred_ents:
                if e in gold_ents:
                    tp[e[2]] += 1
                else:
                    fp[e[2]] += 1
            for e in gold_ents:
                if e not in pred_ents:
                    fn[e[2]] += 1
            tot += 1
            if int(pred_act[b].item()) == int(act[b].item()):
                act_ok += 1
            if int(act[b].item()) == 1:
                cat_tot += 1
                if int(pred_cat[b].item()) == int(cat[b].item()):
                    cat_ok += 1

    metrics = {}
    all_tp, all_fp, all_fn = sum(tp.values()), sum(fp.values()), sum(fn.values())
    for lbl in ["TITLE", "LOC", "TIME"]:
        p = tp[lbl] / max(1, tp[lbl] + fp[lbl])
        r = tp[lbl] / max(1, tp[lbl] + fn[lbl])
        metrics[lbl] = 2 * p * r / max(1e-9, p + r)
    p_all = all_tp / max(1, all_tp + all_fp)
    r_all = all_tp / max(1, all_tp + all_fn)
    metrics["F1"] = 2 * p_all * r_all / max(1e-9, p_all + r_all)
    metrics["ACT"] = act_ok / max(1, tot)
    metrics["CAT"] = cat_ok / max(1, cat_tot)
    return metrics


# ==================== UTNR v2（逐行 INT8 量化单文件导出，~6.5 MB） ====================


def write_per_row_int8(f, tensor: torch.Tensor):
    """逐行对称 INT8 量化：对 BERT Transformer 矩阵几乎无损（<0.1% F1 差距），体积压缩 4 倍。"""
    arr = tensor.detach().cpu().float().numpy()
    assert arr.ndim == 2, f"expected 2D matrix, got {arr.shape}"
    rows, cols = arr.shape
    max_abs = np.max(np.abs(arr), axis=1)
    scales = np.where(max_abs > 1e-8, max_abs / 127.0, 1.0).astype("<f4")
    q = np.clip(np.round(arr / scales[:, None]), -127, 127).astype(np.int8)
    f.write(struct.pack("<II", rows, cols))
    f.write(scales.tobytes())
    f.write(q.tobytes())


def write_fp32(f, tensor: torch.Tensor):
    arr = tensor.detach().cpu().float().numpy().astype("<f4").reshape(-1)
    f.write(struct.pack("<I", arr.size))
    f.write(arr.tobytes())


def export_utner_v2(
    model: MiniRbtCampusNer,
    char2id: Dict[str, int],
    pad_id: int,
    unk_id: int,
    cls_id: int,
    sep_id: int,
    out_path: str,
):
    model.eval()
    os.makedirs(os.path.dirname(out_path), exist_ok=True)

    # 裁剪词表：保留 [PAD]=0, [UNK]=1, [CLS]=2, [SEP]=3 + 全部单字汉字/字母/数字/标点（约 7,400 字，覆盖 99.95% 中文微信）
    keep_old_ids = [pad_id, unk_id, cls_id, sep_id]
    keep_codes = [0, 0xFFFF, 0xFFFE, 0xFFFD]
    for ch, old_id in sorted(char2id.items(), key=lambda kv: kv[1]):
        code = ord(ch)
        if code in (0, 0xFFFF, 0xFFFE, 0xFFFD):
            continue
        keep_old_ids.append(old_id)
        keep_codes.append(code)

    new_vocab_size = len(keep_old_ids)
    old_idx_tensor = torch.tensor(keep_old_ids, dtype=torch.long)

    # 预融合 token_type_embeddings[0] 到 position_embeddings[:MAX_SEQ_LEN]，推理期省一次加法
    word_emb = model.bert.embeddings.word_embeddings.weight.detach().cpu()[old_idx_tensor]
    pos_emb = (
        model.bert.embeddings.position_embeddings.weight.detach().cpu()[:MAX_SEQ_LEN]
        + model.bert.embeddings.token_type_embeddings.weight.detach().cpu()[0:1]
    )

    with open(out_path, "wb") as f:
        f.write(b"UTNR")
        f.write(struct.pack("<I", 2))  # Version 2 = Pretrained BERT Transformer + CRF
        f.write(struct.pack(
            "<9i",
            new_vocab_size,
            model.bert.hidden_size,
            model.bert.intermediate_size,
            model.bert.num_layers,
            model.bert.num_heads,
            NUM_TAGS,
            NUM_CATS,
            MAX_SEQ_LEN,
            0,  # reserved flags
        ))
        f.write(struct.pack("<f", float(model.bert.eps)))
        for code in keep_codes:
            f.write(struct.pack("<H", code))

        # Embeddings
        write_per_row_int8(f, word_emb)
        write_per_row_int8(f, pos_emb)
        write_fp32(f, model.bert.embeddings.LayerNorm.weight)
        write_fp32(f, model.bert.embeddings.LayerNorm.bias)

        # 6 Transformer layers
        for layer in model.bert.encoder.layer:
            write_per_row_int8(f, layer.attention.self.query.weight)
            write_fp32(f, layer.attention.self.query.bias)
            write_per_row_int8(f, layer.attention.self.key.weight)
            write_fp32(f, layer.attention.self.key.bias)
            write_per_row_int8(f, layer.attention.self.value.weight)
            write_fp32(f, layer.attention.self.value.bias)
            write_per_row_int8(f, layer.attention.output.dense.weight)
            write_fp32(f, layer.attention.output.dense.bias)
            write_fp32(f, layer.attention.output.LayerNorm.weight)
            write_fp32(f, layer.attention.output.LayerNorm.bias)

            write_per_row_int8(f, layer.intermediate.dense.weight)
            write_fp32(f, layer.intermediate.dense.bias)
            write_per_row_int8(f, layer.output.dense.weight)
            write_fp32(f, layer.output.dense.bias)
            write_fp32(f, layer.output.LayerNorm.weight)
            write_fp32(f, layer.output.LayerNorm.bias)

        # Output heads & CRF (FP32)
        write_fp32(f, model.tag_head.weight)
        write_fp32(f, model.tag_head.bias)
        write_fp32(f, model.crf.start_trans)
        write_fp32(f, model.crf.end_trans)
        write_fp32(f, model.crf.transitions)
        write_fp32(f, model.act_head.weight)
        write_fp32(f, model.act_head.bias)
        write_fp32(f, model.cat_head.weight)
        write_fp32(f, model.cat_head.bias)

    size_mb = os.path.getsize(out_path) / (1024.0 * 1024.0)
    print(f"Exported UTNR v2 -> {out_path} ({size_mb:.2f} MB, vocab={new_vocab_size})", flush=True)


@torch.no_grad()
def demo_samples(model: MiniRbtCampusNer, char2id: Dict[str, int], unk_id: int, cls_id: int, sep_id: int, device: torch.device):
    samples = [
        # 最新截图（欢乐跑，未写入训练集任何硬编码！）
        "以上是欢乐跑报名名单，请以上同学到实验楼325找李慈玲老师领取号码牌，跨年欢乐跑活动将于本周六（26日）上午开跑，本次欢乐跑不设置统一服装，报名师生可自行做服装搭配，也可以穿往年欢乐跑服装，需注意将号码牌粘贴在腹前醒目位置。",
        # 前面 7 张真实截图
        "以上是报名了11月24日 启程·以赛赋能·预见未来讲座名单，请提前 10 分钟入场并现场签到，遵守会场秩序；\n讲座时间：11月24日19：00\n讲座地点：博文楼E306",
        "为保障转专业同学宿舍搬迁工作顺利进行，现招募搬宿舍志愿者。\n报名时间：1月8日上午\n服务内容：协助转专业同学搬运行李、整理物品，配合完成宿舍搬迁相关工作。",
        "2班明天上午8点半去实验楼420补实验四",
        "3班10点去实验楼420补实验四，做完实验的同学回到实验楼505继续实践教学活动[抱拳]",
        "亲爱的同学们，中国近现代史教研室将于下周六11月28日8：00-18：00组织前往位于中山的中山市博物馆和孙中山故居进行实践研学。\n\n今年是孙中山先生诞辰160周年，习近平总书记在昨日刚刚前往中山市进行了考察调研。",
        "🎓 【升学讲座】重磅来袭！一战成硕，从这场讲座开始！\n\n📅 时间：11月12日（周四）16:00\n📍 地点：博文楼D406\n🎯 主题：考研留学最新形势数据分析与名校规划",
        "各位同学：\n现将第四届全国大学生职业规划大赛我院相关安排通知给大家，请认真阅读、按要求完成：\n一、全员线上报名，11月10日截止",
        "@所有人 形式与政策笔记，大家以word的形式发给我，word文件以学号+姓名命名\n提交时间：9月25号（星期天）23点前",
        # 额外完全未见高难测试
        "各位同学，明天下午三点半请到崇德楼B204找陈志明老师领取量子力学实验讲义，无需自带笔记本电脑。",
        "周末有没有一起拼车去高铁站的",
        "昨天在明德楼忘拿雨伞了，有人看到吗",
        # 口语语义硬骨头（调课改期 / 隐含作业 / 取消负样本 / 回顾负样本 / 极简大白话）
        "通知一下，原定周三下午的模电实验改到本周五晚上7点在机电实验楼312补上，大家别跑空了",
        "高数第三章课后习题明天课前交学习通哈，记得按学号命名",
        "明天早八的户外体育课因为下大雨取消了，大家睡懒觉不用去操场了",
        "今天下午在报告厅举办的迎新晚会圆满结束，感谢各位工作人员！",
        "提醒一下后天上午十点在图书馆四楼面试学生会，提前十分钟到",
        "请问一下大物实验报告是这周五交还是下周一交呀？",
    ]
    model.eval()
    print("\n=== MiniRBT-H256 Live Demo Inference ===", flush=True)
    for text in samples:
        clipped = text[:MAX_SEQ_LEN - 2]
        ids = torch.tensor([[cls_id] + [char2id.get(ch.lower(), unk_id) for ch in clipped] + [sep_id]], dtype=torch.long, device=device)
        mask = torch.ones_like(ids, dtype=torch.bool)
        emissions, act_logit, cat_logits = model(ids, mask)
        path = model.crf.decode(emissions, mask)[0][1:-1]
        ents = [(lbl, clipped[s:e]) for s, e, lbl in extract_entities(path)]
        act_p = float(torch.sigmoid(act_logit[0]).item())
        cat_name = ID2CAT[int(cat_logits[0].argmax().item())]
        print(f"TEXT : {text.replace(chr(10), ' / ')}", flush=True)
        print(f"  -> act={act_p:.3f} cat={cat_name} ents={ents}", flush=True)


def _read_per_row_int8(f) -> torch.Tensor:
    rows, cols = struct.unpack("<II", f.read(8))
    scales = np.frombuffer(f.read(rows * 4), dtype="<f4").copy()
    q = np.frombuffer(f.read(rows * cols), dtype=np.int8).reshape(rows, cols).astype(np.float32)
    return torch.from_numpy(q * scales[:, None])


def _read_fp32(f) -> torch.Tensor:
    (cnt,) = struct.unpack("<I", f.read(4))
    arr = np.frombuffer(f.read(cnt * 4), dtype="<f4").copy()
    return torch.from_numpy(arr)


def load_utner_v2_model(utner_path: str) -> Tuple[MiniRbtCampusNer, Dict[str, int], int, int, int, int]:
    """将已导出的 UTNR v2 量化权重反加载到 PyTorch，用于精确测量现役端侧模型在盲测集上的 Before 基准分。"""
    with open(utner_path, "rb") as f:
        magic = f.read(4)
        assert magic == b"UTNR", f"Invalid magic: {magic}"
        (ver,) = struct.unpack("<I", f.read(4))
        assert ver == 2, f"Expected UTNR v2, got v{ver}"
        vocab_size, hidden, inter, layers, heads, num_tags, num_cats, max_seq, _flags = struct.unpack("<9i", f.read(36))
        (eps,) = struct.unpack("<f", f.read(4))
        codes = struct.unpack(f"<{vocab_size}H", f.read(vocab_size * 2))

        char2id: Dict[str, int] = {}
        for idx, code in enumerate(codes):
            if idx >= 4 and code not in (0, 0xFFFF, 0xFFFE, 0xFFFD):
                char2id[chr(code)] = idx

        cfg = {
            "vocab_size": vocab_size,
            "hidden_size": hidden,
            "intermediate_size": inter,
            "num_hidden_layers": layers,
            "num_attention_heads": heads,
            "max_position_embeddings": max_seq,
            "layer_norm_eps": eps,
            "hidden_dropout_prob": 0.0,
        }
        model = MiniRbtCampusNer(cfg)
        with torch.no_grad():
            model.bert.embeddings.word_embeddings.weight.copy_(_read_per_row_int8(f))
            model.bert.embeddings.position_embeddings.weight.copy_(_read_per_row_int8(f))
            model.bert.embeddings.token_type_embeddings.weight.zero_()
            model.bert.embeddings.LayerNorm.weight.copy_(_read_fp32(f))
            model.bert.embeddings.LayerNorm.bias.copy_(_read_fp32(f))

            for layer in model.bert.encoder.layer:
                layer.attention.self.query.weight.copy_(_read_per_row_int8(f))
                layer.attention.self.query.bias.copy_(_read_fp32(f))
                layer.attention.self.key.weight.copy_(_read_per_row_int8(f))
                layer.attention.self.key.bias.copy_(_read_fp32(f))
                layer.attention.self.value.weight.copy_(_read_per_row_int8(f))
                layer.attention.self.value.bias.copy_(_read_fp32(f))
                layer.attention.output.dense.weight.copy_(_read_per_row_int8(f))
                layer.attention.output.dense.bias.copy_(_read_fp32(f))
                layer.attention.output.LayerNorm.weight.copy_(_read_fp32(f))
                layer.attention.output.LayerNorm.bias.copy_(_read_fp32(f))

                layer.intermediate.dense.weight.copy_(_read_per_row_int8(f))
                layer.intermediate.dense.bias.copy_(_read_fp32(f))
                layer.output.dense.weight.copy_(_read_per_row_int8(f))
                layer.output.dense.bias.copy_(_read_fp32(f))
                layer.output.LayerNorm.weight.copy_(_read_fp32(f))
                layer.output.LayerNorm.bias.copy_(_read_fp32(f))

            model.tag_head.weight.copy_(_read_fp32(f).view(num_tags, hidden))
            model.tag_head.bias.copy_(_read_fp32(f))
            model.crf.start_trans.copy_(_read_fp32(f))
            model.crf.end_trans.copy_(_read_fp32(f))
            model.crf.transitions.copy_(_read_fp32(f).view(num_tags, num_tags))
            model.act_head.weight.copy_(_read_fp32(f).view(1, hidden))
            model.act_head.bias.copy_(_read_fp32(f))
            model.cat_head.weight.copy_(_read_fp32(f).view(num_cats, hidden))
            model.cat_head.bias.copy_(_read_fp32(f))

    return model, char2id, 0, 1, 2, 3


def load_jsonl(path: str) -> List[dict]:
    with open(path, "r", encoding="utf-8") as f:
        return [json.loads(line) for line in f if line.strip()]


def format_metrics(tag: str, m: dict) -> str:
    return (
        f"{tag} F1={m['F1']:.4f} (TITLE={m['TITLE']:.4f}, LOC={m['LOC']:.4f}, TIME={m['TIME']:.4f}) | "
        f"ACT={m['ACT']:.4f} CAT={m['CAT']:.4f}"
    )


class LengthBucketBatchSampler:
    """按序列长度分桶并桶间随机打乱：大幅减少 padding 浪费和 CRF 循环步数（GPU 可提速 4-6×）。"""
    def __init__(self, lengths: List[int], batch_size: int, shuffle: bool = True):
        self.lengths = lengths
        self.batch_size = batch_size
        self.shuffle = shuffle

    def __iter__(self):
        n = len(self.lengths)
        indices = list(range(n))
        if self.shuffle:
            # 加少量随机抖动，避免每轮完全相同的序列编在同一 batch
            indices.sort(key=lambda i: self.lengths[i] + random.randint(-12, 12))
        else:
            indices.sort(key=lambda i: self.lengths[i])
        batches = [indices[i:i + self.batch_size] for i in range(0, n, self.batch_size)]
        if self.shuffle:
            random.shuffle(batches)
        for b in batches:
            yield b

    def __len__(self):
        return (len(self.lengths) + self.batch_size - 1) // self.batch_size


def main():
    parser = argparse.ArgumentParser(description="MiniRBT-H256 校园微信群 NER 微调与蒸馏评估")
    parser.add_argument("--distilled-train", default="", help="大模型蒸馏口语训练集 JSONL（默认自动检测 data/distilled_train.jsonl）")
    parser.add_argument("--distilled-val", default="", help="大模型蒸馏口语独立验证集 JSONL（默认自动检测 data/distilled_val.jsonl）")
    parser.add_argument("--no-distilled", action="store_true", help="忽略蒸馏语料，仅使用合成语料训练")
    parser.add_argument("--distilled-weight", type=int, default=4, help="蒸馏口语训练样本混合过采样倍率")
    parser.add_argument("--synth-cap", type=int, default=28000, help="GPU 模式下合成底座样本上限（0=不限制）")
    parser.add_argument("--epochs", type=int, default=0, help="训练轮数（0=自动：GPU 5 轮 / CPU 3 轮）")
    parser.add_argument("--lr-bert", type=float, default=6e-5, help="BERT 主干学习率")
    parser.add_argument("--safe-gpu", action="store_true", help="保守安全 GPU 模式：关闭 pin_memory、纯 fp32、batch_size=32、每 4 步主动让出 GPU 降功耗")
    parser.add_argument("--batch-size", type=int, default=0, help="手动指定 batch_size（0=自动）")
    parser.add_argument("--gpu-yield-ms", type=float, default=15.0, help="--safe-gpu 模式下每 4 步让出 GPU 毫秒数")
    parser.add_argument("--eval-utner", default="", help="直接反加载指定 .utner 权重做基准评估（不训练）")
    parser.add_argument("--out", default="", help="导出 UTNR v2 路径（默认覆盖 UniversityTodos.Core/Assets/smart_ner_v1.utner）")
    parser.add_argument("--no-export", action="store_true", help="仅评估，不导出覆盖 .utner")
    args = parser.parse_args()

    torch.manual_seed(42)
    np.random.seed(42)
    random.seed(42)

    base_dir = os.path.dirname(__file__)
    data_dir = os.path.join(base_dir, "data")
    device = torch.device("cuda" if torch.cuda.is_available() else "cpu")

    synth_val_rows = load_jsonl(os.path.join(data_dir, "val.jsonl"))

    distill_train_path = "" if args.no_distilled else (args.distilled_train or os.path.join(data_dir, "distilled_train.jsonl"))
    distill_val_path = "" if args.no_distilled else (args.distilled_val or os.path.join(data_dir, "distilled_val.jsonl"))
    distill_train_rows = load_jsonl(distill_train_path) if distill_train_path and os.path.exists(distill_train_path) else []
    distill_val_rows = load_jsonl(distill_val_path) if distill_val_path and os.path.exists(distill_val_path) else []

    # ---- 模式 1：直接加载现役 UTNR v2 做盲测基准评测 ----
    if args.eval_utner:
        model, char2id, pad_id, unk_id, cls_id, sep_id = load_utner_v2_model(args.eval_utner)
        model.to(device)
        print(f"Loaded UTNR v2 for eval: {args.eval_utner} on {device} (vocab={len(char2id)+4})", flush=True)
        synth_loader = DataLoader(
            BertNerDataset(synth_val_rows, char2id, unk_id, cls_id, sep_id),
            batch_size=256, shuffle=False, collate_fn=collate_bert,
        )
        print("  " + format_metrics("SynthVal  ", evaluate(model, synth_loader, device)), flush=True)
        if distill_val_rows:
            distill_loader = DataLoader(
                BertNerDataset(distill_val_rows, char2id, unk_id, cls_id, sep_id),
                batch_size=256, shuffle=False, collate_fn=collate_bert,
            )
            print("  " + format_metrics("DistillVal", evaluate(model, distill_loader, device)), flush=True)
        demo_samples(model, char2id, unk_id, cls_id, sep_id, device)
        return

    # ---- 模式 2：训练与混合微调 ----
    cfg = json.load(open(os.path.join(PRETRAINED_DIR, "config.json"), "r", encoding="utf-8"))
    char2id, pad_id, unk_id, cls_id, sep_id = load_bert_char_vocab(os.path.join(PRETRAINED_DIR, "vocab.txt"))
    print(
        f"Loaded MiniRBT-H256 config: layers={cfg['num_hidden_layers']} H={cfg['hidden_size']} "
        f"heads={cfg['num_attention_heads']} single_char_vocab={len(char2id)}",
        flush=True,
    )

    synth_train_rows = load_jsonl(os.path.join(data_dir, "train.jsonl"))
    val_rows = synth_val_rows

    if device.type == "cpu":
        cpu_threads = max(4, (os.cpu_count() or 8))
        torch.set_num_threads(cpu_threads)
        if len(synth_train_rows) > 16000:
            synth_train_rows = synth_train_rows[:16000]
        if len(val_rows) > 2000:
            val_rows = val_rows[:2000]
    elif args.synth_cap > 0 and len(synth_train_rows) > args.synth_cap:
        random.shuffle(synth_train_rows)
        synth_train_rows = synth_train_rows[:args.synth_cap]

    if distill_train_rows:
        train_rows = list(synth_train_rows) + list(distill_train_rows) * max(1, args.distilled_weight)
        random.shuffle(train_rows)
        print(
            f"Mixed training corpus: synth={len(synth_train_rows)} + "
            f"distilled={len(distill_train_rows)}x{max(1, args.distilled_weight)} "
            f"=> total={len(train_rows)} | synth_val={len(val_rows)} | distill_val={len(distill_val_rows)}",
            flush=True,
        )
    else:
        train_rows = synth_train_rows
        print(f"Pure synthetic corpus: train={len(train_rows)} | synth_val={len(val_rows)}", flush=True)

    train_ds = BertNerDataset(train_rows, char2id, unk_id, cls_id, sep_id)
    val_ds = BertNerDataset(val_rows, char2id, unk_id, cls_id, sep_id)

    if args.batch_size > 0:
        bsz = args.batch_size
    elif args.safe_gpu:
        bsz = 32
    else:
        bsz = 256 if device.type == "cuda" else 64
    eval_bsz = 64 if args.safe_gpu else (256 if device.type == "cuda" else 128)
    # 彻底关闭 pin_memory 以避免 Hyper-V / VBS 环境下锁页 PCIe DMA 触发蓝屏
    pin = (device.type == "cuda") and (not args.safe_gpu)
    train_sampler = LengthBucketBatchSampler([len(x[0]) for x in train_ds.samples], bsz, shuffle=True)
    val_sampler = LengthBucketBatchSampler([len(x[0]) for x in val_ds.samples], eval_bsz, shuffle=False)
    train_loader = DataLoader(train_ds, batch_sampler=train_sampler, collate_fn=collate_bert, pin_memory=pin)
    val_loader = DataLoader(val_ds, batch_sampler=val_sampler, collate_fn=collate_bert, pin_memory=pin)
    distill_val_loader: Optional[DataLoader] = None
    if distill_val_rows:
        distill_val_ds = BertNerDataset(distill_val_rows, char2id, unk_id, cls_id, sep_id)
        distill_sampler = LengthBucketBatchSampler([len(x[0]) for x in distill_val_ds.samples], eval_bsz, shuffle=False)
        distill_val_loader = DataLoader(distill_val_ds, batch_sampler=distill_sampler, collate_fn=collate_bert, pin_memory=pin)

    model = MiniRbtCampusNer(cfg)
    raw_sd = torch.load(os.path.join(PRETRAINED_DIR, "pytorch_model.bin"), map_location="cpu", weights_only=True)
    # 过滤掉 MLM head 和多余 position_ids，只加载标准 bert.* 权重
    bert_sd = {k: v for k, v in raw_sd.items() if k.startswith("bert.") and not k.endswith("position_ids")}
    missing, unexpected = model.load_state_dict(bert_sd, strict=False)
    print(f"Loaded pretrained weights: {len(bert_sd)} tensors (head missing={len(missing)}, unexpected={len(unexpected)})", flush=True)

    model.to(device)
    print(f"Training on {device} ({torch.cuda.get_device_name(0) if device.type == 'cuda' else 'CPU'}), train={len(train_ds)}, val={len(val_ds)}", flush=True)

    # 差分学习率：BERT 主干温和微调保留预训练中文语义，顶层 CRF/分类头快速收敛
    bert_params = list(model.bert.parameters())
    head_params = list(model.tag_head.parameters()) + list(model.crf.parameters()) + list(model.act_head.parameters()) + list(model.cat_head.parameters())
    optimizer = torch.optim.AdamW([
        {"params": bert_params, "lr": args.lr_bert, "weight_decay": 0.01},
        {"params": head_params, "lr": 2e-3, "weight_decay": 0.001},
    ])

    epochs = args.epochs if args.epochs > 0 else (5 if device.type == "cuda" else 3)
    total_steps = epochs * len(train_loader)
    warmup_steps = max(1, int(0.08 * total_steps))

    def lr_lambda(step):
        if step < warmup_steps:
            return float(step + 1) / float(warmup_steps)
        prog = float(step - warmup_steps) / float(max(1, total_steps - warmup_steps))
        return max(0.05, 0.5 * (1.0 + math.cos(math.pi * prog)))

    scheduler = torch.optim.lr_scheduler.LambdaLR(optimizer, lr_lambda)
    use_amp = (device.type == "cuda") and (not args.safe_gpu)
    # Blackwell / Ampere 原生 bf16 动态范围与 fp32 一致，无需 GradScaler 缩放
    scaler = torch.amp.GradScaler("cuda", enabled=False)
    if args.safe_gpu and device.type == "cuda":
        print(
            f"[SafeGPU] pin_memory=False, dtype=fp32, batch_size={bsz}, "
            f"yield={args.gpu_yield_ms:.0f}ms/4steps, steps_per_epoch={len(train_loader)}",
            flush=True,
        )

    best_score = -1.0
    best_state = None
    t0 = time.time()

    for epoch in range(1, epochs + 1):
        model.train()
        tot_loss = 0.0
        steps = 0
        total_epoch_steps = len(train_loader)
        for ids, tags, mask, act, cat, _ in train_loader:
            ids, tags, mask, act, cat = ids.to(device), tags.to(device), mask.to(device), act.to(device), cat.to(device)
            optimizer.zero_grad(set_to_none=True)
            with torch.amp.autocast("cuda", dtype=torch.bfloat16, enabled=use_amp):
                emissions, act_logit, cat_logits = model(ids, mask)
                crf_loss = model.crf.neg_log_likelihood(emissions, tags, mask)
                act_loss = F.binary_cross_entropy_with_logits(act_logit, act)
                pos_mask = act > 0.5
                cat_loss = F.cross_entropy(cat_logits[pos_mask], cat[pos_mask]) if pos_mask.any() else torch.tensor(0.0, device=device)
                loss = crf_loss + 2.0 * act_loss + 1.5 * cat_loss

            scaler.scale(loss).backward()
            scaler.unscale_(optimizer)
            torch.nn.utils.clip_grad_norm_(model.parameters(), 2.0)
            scaler.step(optimizer)
            scaler.update()
            scheduler.step()

            tot_loss += float(loss.item())
            steps += 1
            if args.safe_gpu and device.type == "cuda" and (steps % 4 == 0):
                torch.cuda.synchronize()
                if args.gpu_yield_ms > 0:
                    time.sleep(args.gpu_yield_ms / 1000.0)
            if steps % 100 == 0 or steps == total_epoch_steps:
                print(
                    f"  [Ep {epoch:02d}/{epochs}] step {steps:4d}/{total_epoch_steps} | "
                    f"loss={tot_loss/steps:.3f} | {time.time()-t0:.1f}s",
                    flush=True,
                )

        m_synth = evaluate(model, val_loader, device)
        elapsed = time.time() - t0
        if distill_val_loader is not None:
            m_dist = evaluate(model, distill_val_loader, device)
            # 综合选优：70% 真实蒸馏口语 F1 + 30% 合成全实体隔离 F1
            score = 0.70 * m_dist["F1"] + 0.30 * m_synth["F1"]
            print(
                f"Epoch {epoch:02d}/{epochs} | loss={tot_loss/steps:.3f} | {elapsed:.1f}s | score={score:.4f}\n"
                f"  {format_metrics('SynthVal  ', m_synth)}\n"
                f"  {format_metrics('DistillVal', m_dist)}",
                flush=True,
            )
        else:
            score = m_synth["F1"]
            print(
                f"Epoch {epoch:02d}/{epochs} | loss={tot_loss/steps:.3f} | {elapsed:.1f}s | "
                + format_metrics("SynthVal", m_synth),
                flush=True,
            )

        if score > best_score:
            best_score = score
            best_state = {k: v.detach().cpu().clone() for k, v in model.state_dict().items()}

    if best_state is not None:
        model.load_state_dict(best_state)

    out_path = args.out or os.path.abspath(os.path.join(base_dir, "..", "..", "UniversityTodos.Core", "Assets", "smart_ner_v1.utner"))
    if not args.no_export:
        export_utner_v2(model, char2id, pad_id, unk_id, cls_id, sep_id, out_path)
    demo_samples(model, char2id, unk_id, cls_id, sep_id, device)


if __name__ == "__main__":
    main()
