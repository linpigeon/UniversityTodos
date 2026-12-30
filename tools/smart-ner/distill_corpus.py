#!/usr/bin/env python3
"""
云端大模型 API 蒸馏「真实高校微信群口语语料」脚本（纯标准库，零额外依赖）。

特性：
  1. 24 维真实高校微信群口语与语义场景矩阵（18 类正样本 + 6 类高难负样本）；
  2. 强制要求大模型输出原文逐字精确子串，并通过严格对齐门禁转为 7-tag BIO JSONL；
  3. 支持 8+ 路并发、断点续传（append-only JSONL）、自动去重、分层切分 train/val；
  4. 仅通过环境变量或命令行参数读取 API Key，绝不落盘、绝不打印密钥。

用法示例：
  # 1) 本地自检（不调用网络）
  python distill_corpus.py --dry-run

  # 2) DeepSeek-V3 蒸馏 3000 条真实口语语料
  $env:DISTILL_API_KEY="sk-xxx"
  python distill_corpus.py --provider deepseek --target 3000 --workers 10

  # 3) 硅基流动 / 自定义 OpenAI 兼容接口
  python distill_corpus.py --base-url https://api.siliconflow.cn/v1 --model deepseek-ai/DeepSeek-V3 --target 3000
"""

import argparse
import concurrent.futures
import hashlib
import json
import os
import random
import re
import sys
import threading
import time
import urllib.error
import urllib.request
from collections import Counter
from typing import Any, Dict, List, Optional, Tuple

TAG2ID = {
    "O": 0,
    "B-TITLE": 1,
    "I-TITLE": 2,
    "B-LOC": 3,
    "I-LOC": 4,
    "B-TIME": 5,
    "I-TIME": 6,
}

CAT_NAME_TO_ID = {
    "群通知": 0,
    "会议": 1,
    "讲座": 2,
    "作业": 3,
    "考试": 4,
    "实验": 5,
    "志愿": 6,
}

PROVIDER_PRESETS = {
    "deepseek": ("https://api.deepseek.com/v1", "deepseek-chat"),
    "siliconflow": ("https://api.siliconflow.cn/v1", "deepseek-ai/DeepSeek-V3"),
    "qwen": ("https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen-plus"),
    "openai": ("https://api.openai.com/v1", "gpt-4o-mini"),
}

# ==================== 24 维真实高校微信群口语场景矩阵 ====================

SCENARIOS = [
    # --- 18 类正样本（覆盖口语/长公告/语义推理/边界消歧） ---
    (
        "colloquial_homework",
        1,
        "作业",
        "学委/课代表/任课老师在群里随口催交作业、实验报告、PPT、纸质版或学习通/雨课堂提交；"
        "夹杂文件命名规范（学号+姓名）、查重提醒、抄袭警告或微信表情 [抱拳][微笑]，"
        "要求 TITLE 只抽核心作业名称（绝对不要抽成'以学号+姓名命名'或'发到我邮箱'）。",
    ),
    (
        "reschedule_and_change",
        1,
        "群通知",
        "【语义硬骨头：调课/改期/换教室】消息同时出现「原定时间/原教室」和「调整后的新时间/新教室」，"
        "例如：原定周三下午的模电实验因设备检修改到本周五晚上7点在实验楼312补上。"
        "要求 TIME 只标【最终生效的新时间】，LOC 只标【最终生效的新地点】，绝不标作废的旧时间/旧地点！",
    ),
    (
        "pickup_and_materials",
        1,
        "群通知",
        "领教材、领准考证、领号码牌、领实验服、交体检表/入党申请书/报销单等跑腿类通知；"
        "常出现「到某楼某房间找某某老师领取某某」，要求 LOC 只标房间/办公室（绝不包含'找'字和老师名字），"
        "TITLE 标核心领取/提交事项。",
    ),
    (
        "long_notice_with_noise",
        1,
        "群通知",
        "【语义硬骨头：长公告强去噪】包含前面背景铺垫/领导致辞/名单前缀（如'以上是xx名单'），"
        "中间有活动核心时间和地点，后面附带很长的注意事项/着装要求/自带物品/纪律要求（如'不设置统一服装'、'请提前10分钟签到'）。"
        "要求 TITLE 精准提取核心活动名称，绝不把注意事项或背景句标成 TITLE，绝不把背景里的历史年份/昨日事件标成 TIME。",
    ),
    (
        "lecture_and_career",
        1,
        "讲座",
        "学术讲座、考研/保研/留学分享会、企业宣讲会、双选会、简历门诊、名师讲坛；"
        "可用 Emoji 分行（📅📍🎯）或公众号转发体，或学长随口安利体，包含讲座主题、教室/报告厅/腾讯会议号、具体时间。",
    ),
    (
        "exam_and_cert",
        1,
        "考试",
        "期中/期末考、缓考、补考、随堂测验、机考、四六级口语/笔试、教资面试、普通话测试、计算机二级；"
        "包含考场号/机房/教务系统查考场、考试时间（可含周次/节次如第17周周四3-4节）及带学生证等提醒。",
    ),
    (
        "lab_and_practice",
        1,
        "实验",
        "理工医农类实验课、补做实验、金工实习、课程设计验收、实验室安全培训、仿真上机；"
        "口语化表达，常带班级号（如'2班明天8点半去机电楼304补做示波器实验'）或带'穿实验服/带U盘'提醒。",
    ),
    (
        "meeting_and_defense",
        1,
        "会议",
        "年级大会、主题班会、团日活动、党支部大会、班委例会、社团招新面试、大创中期答辩、毕业论文开题/预答辩；"
        "可线下会议室或线上腾讯会议/钉钉（带9位会议号），常有'全员必须参加、现场点名、不得请假'等口语。",
    ),
    (
        "volunteer_and_activity",
        1,
        "志愿",
        "宿舍搬迁志愿者、迎新志愿、校园跑/欢乐跑/运动会、献血车、支教招募、图书馆整理志愿、社区义诊；"
        "常带志愿时长激励、招募群/集合地点和活动或报名时间。",
    ),
    (
        "scholarship_and_admin",
        1,
        "群通知",
        "奖学金/助学金评定、综测加分材料审核、医保缴费、选课/退改选、体测预约与补测、心理测评、宿舍卫生安全检查；"
        "口语夹杂截止时间（如'明晚12点前'、'本周五下班前'、'10月15号截止'）和提交地点/线上系统。",
    ),
    (
        "offcampus_field_trip",
        1,
        "群通知",
        "思政课实践研学、企业参访、博物馆/纪念馆/法院/医院/科技馆/实习基地参观、野外地质/生态实习；"
        "常包含校外详细地址（如'位于xx区的xx博物馆'）和集合发车时间，夹杂一段背景介绍。",
    ),
    (
        "online_submission",
        1,
        "作业",
        "纯线上待办：问卷星填写、金山文档/腾讯文档在线收集表填报、超星学习通章节测验、雨课堂随堂作业、GitHub/教务系统提交；"
        "LOC 可标线上平台名（如'学习通'、'腾讯会议 382-491-205'、'教务系统'）或留空。",
    ),
    (
        "ultra_short_colloquial",
        1,
        "群通知",
        "极其简短的大白话口语（12~35字），像同学或班长在微信群随手敲的一句话，带口癖（哈、嗷、一下、别忘了、抓紧），"
        "例如：'大家别忘了今晚8点前把综测表发我微信哈'、'明天下午两点半体育馆测引体向上嗷'。",
    ),
    (
        "multi_clause_single_main",
        1,
        "群通知",
        "一条消息里提到一个核心事项，但夹杂前因后果、谁没来要扣分、谁已经交了不用管、联系人电话等干扰信息；"
        "测试模型在口语长难句中抓主干 TITLE / LOC / TIME 的抗干扰能力。",
    ),
    (
        "competition_signup",
        1,
        "群通知",
        "全国大学生职业规划大赛、互联网+、挑战杯、数学建模、蓝桥杯、电子设计竞赛、英语演讲比赛的院赛/校赛报名或作品提交通知；"
        "常有'现将xx大赛安排通知如下'结构，要求 TITLE 精准抽出比赛+阶段（如'蓝桥杯校内选拔赛报名'），绝不含'现将'/'各位同学'。",
    ),
    (
        "week_and_period_time",
        1,
        "实验",
        "专门包含高校特色时间表达的口语通知：第几周周几第几节（如'第14周周二3-4节'、'下周三晚9-10节'、'单周周五上午1-2节'）、"
        "早八、午休、晚自习等，要求 TIME 完整覆盖高校周次节次表达。",
    ),
    (
        "diverse_majors",
        1,
        "作业",
        "冷门跨学科专业场景：医学临床见习/解剖实验、法学模拟法庭、艺术画展布展/音乐会彩排、建筑评图答辩、"
        "农学温室采样、体育专项测试、外语口译实训、师范生微格试讲，避免局限于计算机/高数词汇。",
    ),
    (
        "gentle_reminder_followup",
        1,
        "群通知",
        "群里第二次/最后一次催促口语：'还有十几个同学没交xx，今天下午五点系统就关了，抓紧时间'、"
        "'再提醒一遍，后天早上7点半在东门坐大巴去实习基地，千万别迟到[微笑]'。",
    ),
    # --- 6 类高难负样本（actionable = 0，专治误报！） ---
    (
        "neg_smalltalk_carpool",
        0,
        "群通知",
        "【高难负样本：含时间地点的闲聊/拼车/拼单/约饭】例如：'周末有没有去高铁站拼车的'、'明天下午有人去图书馆一起卷吗'、"
        "'今晚8点在二食堂门口取拼单奶茶谁要加一杯'。虽然有时间和地点，但只是同学随口闲聊/约人，不是正式群待办！actionable 必须为 0。",
    ),
    (
        "neg_lost_and_found",
        0,
        "群通知",
        "【高难负样本：失物招领/寻物启事/校园卡】例如：'刚才在博文楼E201捡到一张学生卡，放门卫处了'、"
        "'昨天下午在北区操场丢了一把黑伞，有同学看到吗'。包含时间地点但属于失物招领，不是待办！actionable 必须为 0。",
    ),
    (
        "neg_question_and_complaint",
        0,
        "群通知",
        "【高难负样本：提问/吐槽/确认类口语】例如：'请问高数作业是明天交还是后天交呀？'、'这周四下午的实验课到底上不上啊'、"
        "'刚在教务处排队排了一个小时人都麻了'、'收到谢谢老师[抱拳]'。不是明确安排的待办通知，actionable 必须为 0。",
    ),
    (
        "neg_past_recap",
        0,
        "群通知",
        "【高难负样本：已结束活动的回顾/晒照/表扬】例如：'今天下午在报告厅举办的迎新晚会圆满结束，感谢各位工作人员！照片已上传群相册'、"
        "'昨晚的班会大家讨论得很热烈，下个月再继续加油'。已发生完毕，actionable 必须为 0。",
    ),
    (
        "neg_secondhand_and_ad",
        0,
        "群通知",
        "【高难负样本：二手出物/求教材/兼职/水群转发】例如：'出九成新考研英语真题，明晚可在榕园楼下自取'、"
        "'求购一本二手结构力学教材，有学长学姐出吗'、'今天降温了大家出门记得多穿点衣服'。actionable 必须为 0。",
    ),
    (
        "neg_cancelled_event",
        0,
        "群通知",
        "【高难负样本：取消/放假/无事通知】例如：'明天上午的户外体育课因为下大雨取消了，大家不用去操场了'、"
        "'本周五晚上的自习暂停一次，祝大家周末愉快'、'这周没有班会，大家安心复习'。无需执行任何待办动作，actionable 必须为 0。",
    ),
]

SYSTEM_PROMPT = """你是一位中国高校数据标注专家，正在为端侧中文 BERT（BIO 序列标注 + 分类）蒸馏高质量的真实高校微信群消息训练语料。

请你根据指定的场景，生成自然、逼真、多样、口语化、像真实中国大学生/辅导员/学委/任课老师在微信群里发的消息，并给出**严格逐字精确子串标注**。

### 核心标注规范（必须 100% 遵守！）
1. **逐字精确子串原则**：`title`、`locations`、`times` 中的每一个字符串，必须是 `text` 中**一字不差、连续出现**的原文子串！绝对不要改写、增删字、换标点或自行总结！
2. **actionable（0 或 1）**：
   - `1`：需要学生记住或去做的明确待办/日程/截止/领取/考试/实验/会议/讲座/志愿；
   - `0`：闲聊、拼车、约饭、失物招领、二手交易、纯疑问句、纯情绪吐槽、已结束回顾、纯取消不用去的通知。当 `actionable=0` 时，`title` 为 `""`，`locations` 为 `[]`，`times` 为 `[]`。
3. **title（仅 1 个核心短语，2~28字）**：
   - 干净的核心事项名称，剥离称呼（各位同学/@所有人）、前缀（以上是/现将/通知）、主办方冗余、背景句、文件命名要求（以学号+姓名命名）、注意事项/着装要求（本次活动不设置统一服装）。
   - 若原文是“明天交高数第三章作业”，`title` 标 `"高数第三章作业"` 或 `"交高数第三章作业"`；
   - 若原文是“请到实验楼325找李老师领取号码牌，跨年欢乐跑将于周六上午开跑”，`title` 标 `"跨年欢乐跑"` 或 `"领取号码牌"`（选最核心的一件事，不要把注意事项标进去）。
4. **locations（0~2 个字符串数组）**：
   - 仅标真实地点或线上渠道（如 `"博文楼E306"`、`"实验楼325"`、`"图书馆二楼报告厅"`、`"中山市博物馆和孙中山故居"`、`"腾讯会议 382-491-205"`、`"学习通"`）。
   - **严禁**包含动词或人名（如 `"到实验楼325找"` ❌、`"找李老师"` ❌，只标 `"实验楼325"` ✅）。
   - 若属于调课/改地点，**只标新地点**，绝不标作废的旧地点！
5. **times（0~2 个字符串数组）**：
   - 原文中的有效时间/截止/周次/节次片段（如 `"明天上午8点半"`、`"11月24日19：00"`、`"本周六（26日）上午"`、`"第14周周二3-4节"`、`"明晚10点前"`）。
   - **严禁**标背景科普里的历史时间（如 `"昨日"`、`"去年"`）或调课里已作废的旧时间！
6. **category（严格 7 选 1）**：
   `"群通知"` | `"会议"` | `"讲座"` | `"作业"` | `"考试"` | `"实验"` | `"志愿"`。
7. **互不重叠**：`title`、`locations`、`times` 在 `text` 中占用的字符区间绝不能重叠！
8. **多样性要求**：同一批次内，每条消息的高校楼栋名、课程名、活动名、日期时间、说话语气、长度、标点、称呼必须完全不同，杜绝套路化复读！

### 输出格式
严格输出一个 JSON 对象，不要包含任何解释文字或 Markdown 代码块之外的内容：
```json
{
  "items": [
    {
      "text": "完整微信群消息原文",
      "actionable": 1,
      "category": "作业",
      "title": "原文中的精确子串",
      "locations": ["原文中的精确子串"],
      "times": ["原文中的精确子串"]
    }
  ]
}
```"""

BAD_TITLE_PREFIXES = (
    "各位同学", "同学们", "大家", "请大家", "请各位", "请以上", "以上是", "通知：",
    "通知:", "@所有人", "注意", "温馨提示", "提醒一下", "收到", "本次", "不设置",
    "无需", "不得", "严禁", "关于", "现将", "为保障", "为了",
)
BAD_LOC_TRAILING = ("找", "去", "到", "上", "领", "交", "开", "做", "看", "进")


def normalize_base_url(url: str) -> str:
    url = url.strip().rstrip("/")
    if not url.endswith("/v1") and not url.endswith("/compatible-mode/v1"):
        # 尊重用户自定义路径，只在明显是裸域时补 /v1
        if url.count("/") <= 2:
            url = url + "/v1"
    return url


def extract_json_object(raw_content: str) -> Optional[dict]:
    s = raw_content.strip()
    if s.startswith("```"):
        s = re.sub(r"^```(?:json)?\s*", "", s, flags=re.IGNORECASE)
        s = re.sub(r"\s*```$", "", s)
    start = s.find("{")
    end = s.rfind("}")
    if start < 0 or end <= start:
        return None
    try:
        return json.loads(s[start:end + 1])
    except json.JSONDecodeError:
        return None


def find_best_span(text: str, sub: str, occupied: List[bool], prefer_last: bool = False) -> Optional[Tuple[int, int]]:
    """在原文中查找未与已有标注冲突的精确子串位置；调课类场景可优先靠后位置（新时间/新地点）。"""
    if not sub:
        return None
    matches = []
    pos = 0
    while True:
        idx = text.find(sub, pos)
        if idx < 0:
            break
        end = idx + len(sub)
        if not any(occupied[idx:end]):
            matches.append((idx, end))
        pos = idx + 1
    if not matches:
        return None
    return matches[-1] if prefer_last else matches[0]


def validate_and_align_item(
    raw_item: Dict[str, Any],
    scenario_key: str,
    expected_actionable: int,
) -> Tuple[Optional[dict], str]:
    """严格零幻觉子串对齐与质检门禁，合格则直接转为 7-tag BIO 训练样本。"""
    text = str(raw_item.get("text", "")).strip()
    if len(text) < 6 or len(text) > 240:
        return None, "bad_len"

    act_val = raw_item.get("actionable", expected_actionable)
    actionable = 1 if int(bool(act_val)) == 1 else 0
    # 负样本场景强校验，防止模型走神把负样本标成正样本
    if expected_actionable == 0 and actionable != 0:
        return None, "neg_scene_marked_pos"

    cat_name = str(raw_item.get("category", "群通知")).strip()
    cat_id = CAT_NAME_TO_ID.get(cat_name, 0)

    n = len(text)
    tags = [0] * n
    occupied = [False] * n

    if actionable == 0:
        return {
            "text": text,
            "tags": tags,
            "actionable": 0,
            "category": 0,
            "scenario": scenario_key,
            "source": "llm_distill",
        }, "ok"

    # ---- 正样本校验 ----
    title = str(raw_item.get("title", "")).strip()
    if isinstance(raw_item.get("title"), list):
        title = str(raw_item["title"][0]).strip() if raw_item["title"] else ""

    if len(title) < 2 or len(title) > 36:
        return None, "bad_title_len"
    for bad_pre in BAD_TITLE_PREFIXES:
        if title.startswith(bad_pre) and len(title) > len(bad_pre) + 1:
            return None, "bad_title_prefix"
    if re.search(r"^(?:以?学号\+?姓名|请提前|自带|不设置|无需)", title):
        return None, "bad_title_noise"

    raw_locs = raw_item.get("locations", raw_item.get("location", []))
    if isinstance(raw_locs, str):
        raw_locs = [raw_locs] if raw_locs.strip() else []
    elif not isinstance(raw_locs, list):
        raw_locs = []
    locs = [str(x).strip() for x in raw_locs if str(x).strip()][:2]

    raw_times = raw_item.get("times", raw_item.get("time", []))
    if isinstance(raw_times, str):
        raw_times = [raw_times] if raw_times.strip() else []
    elif not isinstance(raw_times, list):
        raw_times = []
    times = [str(x).strip() for x in raw_times if str(x).strip()][:2]

    # 对地点做严格尾部动词检查
    for loc in locs:
        if len(loc) < 2 or len(loc) > 32:
            return None, "bad_loc_len"
        if loc[-1] in BAD_LOC_TRAILING:
            return None, "bad_loc_trailing"
        if re.fullmatch(r"[\u4e00-\u9fa5]{2,3}老师", loc):
            return None, "loc_is_person"

    # 对时间做基本合理性检查
    for tm in times:
        if len(tm) < 2 or len(tm) > 36:
            return None, "bad_time_len"

    prefer_last = (scenario_key == "reschedule_and_change")

    def mark(span_text: str, b_tag: str, i_tag: str, pref_last: bool) -> bool:
        sp = find_best_span(text, span_text, occupied, prefer_last=pref_last)
        if sp is None:
            return False
        s, e = sp
        tags[s] = TAG2ID[b_tag]
        for k in range(s + 1, e):
            tags[k] = TAG2ID[i_tag]
        for k in range(s, e):
            occupied[k] = True
        return True

    # 先标 TITLE（必须对齐成功），再标 TIME 与 LOC（任何一项给出却未对齐成功就整条丢弃，保证零幻觉！）
    if not mark(title, "B-TITLE", "I-TITLE", False):
        return None, "title_not_aligned"
    for tm in times:
        if not mark(tm, "B-TIME", "I-TIME", prefer_last):
            return None, "time_not_aligned"
    for loc in locs:
        if not mark(loc, "B-LOC", "I-LOC", prefer_last):
            return None, "loc_not_aligned"

    # 正样本至少应有时间或地点之一，否则容易和无时效通知混淆（允许少量无地点纯线上/口语任务，但需至少有时间或地点）
    if not times and not locs:
        return None, "missing_both_time_and_loc"

    return {
        "text": text,
        "tags": tags,
        "actionable": 1,
        "category": cat_id,
        "scenario": scenario_key,
        "source": "llm_distill",
    }, "ok"


def call_openai_chat(
    base_url: str,
    api_key: str,
    model: str,
    user_prompt: str,
    temperature: float,
    timeout: int,
) -> Tuple[str, int, int]:
    endpoint = normalize_base_url(base_url) + "/chat/completions"
    payload = {
        "model": model,
        "temperature": temperature,
        "max_tokens": 3600,
        "response_format": {"type": "json_object"},
        "messages": [
            {"role": "system", "content": SYSTEM_PROMPT},
            {"role": "user", "content": user_prompt},
        ],
    }
    body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
    req = urllib.request.Request(
        endpoint,
        data=body,
        headers={
            "Content-Type": "application/json",
            "Authorization": f"Bearer {api_key}",
        },
        method="POST",
    )
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            data = json.loads(resp.read().decode("utf-8"))
    except urllib.error.HTTPError as e:
        err_body = ""
        try:
            err_body = e.read().decode("utf-8", errors="ignore")[:300]
        except Exception:
            pass
        # 兼容不支持 response_format 的接口
        if e.code == 400 and "response_format" in err_body:
            payload.pop("response_format", None)
            req2 = urllib.request.Request(
                endpoint,
                data=json.dumps(payload, ensure_ascii=False).encode("utf-8"),
                headers={
                    "Content-Type": "application/json",
                    "Authorization": f"Bearer {api_key}",
                },
                method="POST",
            )
            with urllib.request.urlopen(req2, timeout=timeout) as resp2:
                data = json.loads(resp2.read().decode("utf-8"))
        else:
            raise RuntimeError(f"HTTP {e.code}: {err_body}") from e

    content = data["choices"][0]["message"]["content"]
    usage = data.get("usage") or {}
    return content, int(usage.get("prompt_tokens", 0)), int(usage.get("completion_tokens", 0))


def build_batch_prompt(scenario: Tuple[str, int, str, str], batch_size: int, seed_hint: int) -> str:
    key, act, cat, desc = scenario
    styles = [
        "微信群随口大白话、带点口癖和简称",
        "辅导员/班委正式但接地气的群公告（可分两三行）",
        "带 @所有人 或 [抱拳][微笑][收到] 等微信表情符号的真实群消息",
        "夹杂背景说明/注意事项/人数名单前缀的复合消息",
        "极简短句或手机语音转文字口吻（少标点、偏口语）",
    ]
    picked_style = styles[seed_hint % len(styles)]
    act_hint = (
        f"本批次全部为【正样本 actionable=1】，主要类别倾向「{cat}」（如内容更贴合其他类别也可按实际 7 选 1 标注）。"
        if act == 1
        else "本批次全部为【高难负样本 actionable=0】，title 必须为 \"\"，locations 和 times 必须为 []，尽量包含真实的时间词或校园地点词以提升抗干扰难度！"
    )
    return (
        f"请一次性生成 {batch_size} 条风格各异的中国高校微信群消息并标注。\n"
        f"- 场景主题：{key}\n"
        f"- 场景说明：{desc}\n"
        f"- 表达风格侧重：{picked_style}\n"
        f"- 样本属性：{act_hint}\n"
        f"- 多样性编号：#{seed_hint}（请刻意避开重复的楼栋、课程、人名、时间与开头模板！）\n"
        f"请直接输出严格符合要求的 JSON 对象。"
    )


def text_fingerprint(text: str) -> str:
    norm = re.sub(r"[\s，。！？、：；,.!?:;~\-—()（）【】\[\]]+", "", text.lower())
    return hashlib.sha1(norm.encode("utf-8")).hexdigest()


def split_stratified(rows: List[dict], val_ratio: float, seed: int = 2026) -> Tuple[List[dict], List[dict]]:
    rng = random.Random(seed)
    by_scenario: Dict[str, List[dict]] = {}
    for r in rows:
        by_scenario.setdefault(r.get("scenario", "unknown"), []).append(r)

    train_rows, val_rows = [], []
    for key in sorted(by_scenario.keys()):
        bucket = list(by_scenario[key])
        rng.shuffle(bucket)
        n_val = max(1, int(round(len(bucket) * val_ratio))) if len(bucket) >= 5 else 0
        val_rows.extend(bucket[:n_val])
        train_rows.extend(bucket[n_val:])

    rng.shuffle(train_rows)
    rng.shuffle(val_rows)
    return train_rows, val_rows


def run_dry_test():
    """不发网络请求，验证对齐门禁、去噪校验、负样本拒绝和分层切分全链路。"""
    samples = [
        (
            "reschedule_and_change",
            1,
            {
                "text": "通知一下，原定周三下午的模电实验因设备检修改到本周五晚上7点在机电实验楼312补上，记得带实验报告册。",
                "actionable": 1,
                "category": "实验",
                "title": "模电实验",
                "locations": ["机电实验楼312"],
                "times": ["本周五晚上7点"],
            },
            True,
        ),
        (
            "pickup_and_materials",
            1,
            {
                "text": "请报名同学明天上午到明德楼208找王老师领准考证",
                "actionable": 1,
                "category": "群通知",
                "title": "领准考证",
                "locations": ["明德楼208找"],  # 应被尾部动词拦截！
                "times": ["明天上午"],
            },
            False,
        ),
        (
            "colloquial_homework",
            1,
            {
                "text": "@所有人 形势与政策论文今晚11点前发学委邮箱，文件以学号+姓名命名",
                "actionable": 1,
                "category": "作业",
                "title": "以学号+姓名命名",  # 应被噪声标题拦截！
                "locations": ["学委邮箱"],
                "times": ["今晚11点前"],
            },
            False,
        ),
        (
            "neg_lost_and_found",
            0,
            {
                "text": "刚才在图书馆三楼西区捡到一副白色蓝牙耳机，已交给前台阿姨了",
                "actionable": 0,
                "category": "群通知",
                "title": "",
                "locations": [],
                "times": [],
            },
            True,
        ),
        (
            "colloquial_homework",
            1,
            {
                "text": "高数第三章习题明天课前交学习通，逾期系统自动关闭哈",
                "actionable": 1,
                "category": "作业",
                "title": "高数第三章习题",
                "locations": ["学习通"],
                "times": ["明天课前"],
            },
            True,
        ),
    ]
    for sc, exp_act, item, expect_ok in samples:
        out, reason = validate_and_align_item(item, sc, exp_act)
        ok = out is not None
        assert ok == expect_ok, f"Dry-run assertion failed for {sc}: got ok={ok} ({reason}), expect={expect_ok}"
        print(f"[DRY-RUN PASS] {sc:22s} | expect_ok={str(expect_ok):5s} | reason={reason}")
    print("All dry-run alignment & gate checks PASSED!")


def main():
    parser = argparse.ArgumentParser(description="大模型 API 蒸馏高校微信群口语 NER/分类语料")
    parser.add_argument("--dry-run", action="store_true", help="离线自检质检与对齐逻辑，不调用网络")
    parser.add_argument("--provider", choices=list(PROVIDER_PRESETS.keys()), default="deepseek", help="预设服务商")
    parser.add_argument("--base-url", default="", help="自定义 OpenAI 兼容 Base URL（覆盖 --provider）")
    parser.add_argument("--model", default="", help="自定义模型名（覆盖 --provider）")
    parser.add_argument("--api-key", default="", help="API Key（推荐通过环境变量 DISTILL_API_KEY / DEEPSEEK_API_KEY 传入）")
    parser.add_argument("--target", type=int, default=3000, help="目标累计高质量蒸馏样本条数")
    parser.add_argument("--batch-size", type=int, default=12, help="每次 API 请求生成条数")
    parser.add_argument("--workers", type=int, default=8, help="并发请求数")
    parser.add_argument("--temperature", type=float, default=1.05, help="采样温度（提高口语多样性）")
    parser.add_argument("--timeout", type=int, default=90, help="单次请求超时秒数")
    parser.add_argument("--val-ratio", type=float, default=0.14, help="独立盲测口语验证集占比")
    parser.add_argument("--data-dir", default=os.path.join(os.path.dirname(__file__), "data"), help="数据目录")
    args = parser.parse_args()

    if args.dry_run:
        run_dry_test()
        return

    preset_url, preset_model = PROVIDER_PRESETS[args.provider]
    base_url = args.base_url.strip() or preset_url
    model = args.model.strip() or preset_model
    api_key = (
        args.api_key.strip()
        or os.environ.get("DISTILL_API_KEY", "").strip()
        or os.environ.get("DEEPSEEK_API_KEY", "").strip()
        or os.environ.get("OPENAI_API_KEY", "").strip()
    )
    if not api_key:
        print("错误：未检测到 API Key。请设置环境变量 DISTILL_API_KEY（或 DEEPSEEK_API_KEY / OPENAI_API_KEY）后重试。", file=sys.stderr)
        sys.exit(2)

    os.makedirs(args.data_dir, exist_ok=True)
    raw_path = os.path.join(args.data_dir, "distilled_raw.jsonl")
    train_path = os.path.join(args.data_dir, "distilled_train.jsonl")
    val_path = os.path.join(args.data_dir, "distilled_val.jsonl")

    # 断点续传：加载已有高质量样本
    existing_rows: List[dict] = []
    seen_fp = set()
    if os.path.exists(raw_path):
        with open(raw_path, "r", encoding="utf-8") as f:
            for line in f:
                line = line.strip()
                if not line:
                    continue
                try:
                    row = json.loads(line)
                    fp = text_fingerprint(row["text"])
                    if fp not in seen_fp:
                        seen_fp.add(fp)
                        existing_rows.append(row)
                except Exception:
                    continue

    print(
        f"[Distill] endpoint={normalize_base_url(base_url)} model={model} "
        f"existing={len(existing_rows)} target={args.target} workers={args.workers}",
        flush=True,
    )

    if len(existing_rows) < args.target:
        lock = threading.Lock()
        reject_stats = Counter()
        prompt_tokens_total = 0
        completion_tokens_total = 0
        req_ok = 0
        req_err = 0
        t0 = time.time()

        # 按场景均衡分配：正样本 18 类约占 76%，高难负样本 6 类约占 24%
        scenario_counts = Counter(r.get("scenario", "") for r in existing_rows)

        def pick_next_scenario(req_idx: int) -> Tuple[str, int, str, str]:
            with lock:
                # 优先挑当前数量最少的场景，确保 24 类分布均衡
                ordered = sorted(SCENARIOS, key=lambda sc: (scenario_counts[sc[0]], random.random()))
                chosen = ordered[req_idx % min(4, len(ordered))]
                return chosen

        stop_event = threading.Event()
        req_counter = 0

        def worker_loop(worker_id: int):
            nonlocal prompt_tokens_total, completion_tokens_total, req_ok, req_err, req_counter
            while not stop_event.is_set():
                with lock:
                    if len(existing_rows) >= args.target:
                        stop_event.set()
                        return
                    req_counter += 1
                    my_idx = req_counter
                scenario = pick_next_scenario(my_idx)
                prompt = build_batch_prompt(scenario, args.batch_size, my_idx * 17 + worker_id)
                try:
                    content, pt, ct = call_openai_chat(
                        base_url, api_key, model, prompt, args.temperature, args.timeout
                    )
                    obj = extract_json_object(content)
                    if not obj or not isinstance(obj.get("items"), list):
                        with lock:
                            req_err += 1
                            reject_stats["json_parse_fail"] += 1
                        continue

                    accepted_batch = []
                    with lock:
                        prompt_tokens_total += pt
                        completion_tokens_total += ct
                        req_ok += 1
                        for raw_item in obj["items"]:
                            if not isinstance(raw_item, dict):
                                reject_stats["non_dict"] += 1
                                continue
                            aligned, reason = validate_and_align_item(raw_item, scenario[0], scenario[1])
                            if aligned is None:
                                reject_stats[reason] += 1
                                continue
                            fp = text_fingerprint(aligned["text"])
                            if fp in seen_fp:
                                reject_stats["duplicate"] += 1
                                continue
                            seen_fp.add(fp)
                            existing_rows.append(aligned)
                            scenario_counts[scenario[0]] += 1
                            accepted_batch.append(aligned)
                            if len(existing_rows) >= args.target:
                                stop_event.set()
                                break

                        if accepted_batch:
                            with open(raw_path, "a", encoding="utf-8") as wf:
                                for row in accepted_batch:
                                    wf.write(json.dumps(row, ensure_ascii=False) + "\n")

                        if req_ok % 5 == 0 or stop_event.is_set():
                            elapsed = time.time() - t0
                            rate = len(existing_rows) / max(1.0, elapsed)
                            print(
                                f"[Distill] {len(existing_rows):4d}/{args.target} | "
                                f"reqs={req_ok} (err={req_err}) | +{len(accepted_batch):2d} ({scenario[0]}) | "
                                f"tokens={prompt_tokens_total/1000:.1f}k/{completion_tokens_total/1000:.1f}k | "
                                f"{elapsed:.1f}s ({rate:.1f} rows/s)",
                                flush=True,
                            )
                except Exception as ex:
                    err_s = str(ex)
                    with lock:
                        req_err += 1
                        reject_stats["api_error"] += 1
                        if req_err <= 8 or req_err % 10 == 0:
                            print(f"[Distill WARN] worker={worker_id} err={err_s}", file=sys.stderr, flush=True)
                        if "HTTP 401" in err_s or "HTTP 402" in err_s or "HTTP 403" in err_s or (req_err >= 30 and req_ok == 0):
                            print("[Distill FATAL] 鉴权失败、余额不足或连续请求出错，已提前中止。", file=sys.stderr, flush=True)
                            stop_event.set()
                            return
                    time.sleep(1.5)

        with concurrent.futures.ThreadPoolExecutor(max_workers=args.workers) as pool:
            futs = [pool.submit(worker_loop, i) for i in range(args.workers)]
            concurrent.futures.wait(futs)

        print(f"[Distill] Done collecting! total={len(existing_rows)}, reject_top={reject_stats.most_common(8)}", flush=True)

    # 分层切分独立验证集（盲测口语基准）与训练集
    train_rows, val_rows = split_stratified(existing_rows, args.val_ratio)
    with open(train_path, "w", encoding="utf-8") as f:
        for r in train_rows:
            f.write(json.dumps(r, ensure_ascii=False) + "\n")
    with open(val_path, "w", encoding="utf-8") as f:
        for r in val_rows:
            f.write(json.dumps(r, ensure_ascii=False) + "\n")

    pos_cnt = sum(1 for r in existing_rows if r["actionable"] == 1)
    neg_cnt = len(existing_rows) - pos_cnt
    print(
        f"[Distill] Split complete -> train={len(train_rows)} ({train_path}), "
        f"val={len(val_rows)} ({val_path}) | pos={pos_cnt}, neg={neg_cnt}",
        flush=True,
    )


if __name__ == "__main__":
    main()
