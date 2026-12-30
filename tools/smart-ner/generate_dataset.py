#!/usr/bin/env python3
"""
v3 中国高校微信群通知大规模高多样性语料生成器（28,000 训练 + 3,000 隔离实体验证）。

覆盖 20 类真实高校场景 + 跨学科广谱词表 + 高难闲聊负样本 + 多段干扰日期/地点过滤：
  标签体系（7-tag BIO）：
    0: O
    1: B-TITLE   2: I-TITLE   (干净的核心事项标题，剥离主办方/称呼/背景从句/文件命名要求/客套语)
    3: B-LOC     4: I-LOC     (主地点：校内教室/场馆、校外博物馆/故居/基地、线上会议号)
    5: B-TIME    6: I-TIME    (原始时间片段，交由 C# 规则引擎精确换算公历/周次/节次)

  句级类别（7 类）：
    0: 群通知  1: 会议  2: 讲座  3: 作业  4: 考试  5: 实验  6: 志愿
"""

import json
import os
import random
from typing import List, Tuple

TAG2ID = {
    "O": 0,
    "B-TITLE": 1,
    "I-TITLE": 2,
    "B-LOC": 3,
    "I-LOC": 4,
    "B-TIME": 5,
    "I-TIME": 6,
}

CAT_OTHER = 0
CAT_MEETING = 1
CAT_LECTURE = 2
CAT_HOMEWORK = 3
CAT_EXAM = 4
CAT_LAB = 5
CAT_VOLUNTEER = 6

# ==================== 广谱跨学科高校实体词库（训练/验证严格隔离） ====================

BUILDINGS_TRAIN = [
    "明德楼", "博文楼", "至善楼", "弘毅楼", "敏学楼", "怀德楼", "知行楼", "格物楼",
    "致远楼", "博学楼", "思源楼", "逸夫楼", "正心楼", "诚意楼", "雅韵楼", "尚德楼",
    "明理楼", "启智楼", "勤学楼", "立德楼", "树人楼", "育才楼", "润德楼", "景明楼",
    "第一教学楼", "第二教学楼", "第三教学楼", "综合教学楼", "基础实验楼", "机电实验楼",
    "信息实验楼", "工程实训楼", "化学实验楼", "生物实验楼", "物理实验楼", "电子实训楼",
    "教学楼", "实验楼", "实训楼", "科技楼", "信息楼", "主楼", "南楼", "北楼", "东教", "西教",
    "1教", "2教", "3教", "教一", "教二", "教三", "文科楼", "理科楼", "工科楼", "医学楼",
    "法学楼", "外语楼", "音乐楼", "美术楼", "建筑楼", "材料楼", "能源楼", "生命科学楼",
]

BUILDINGS_VAL = [
    "崇德楼", "求是楼", "笃行楼", "景行楼", "厚德楼", "慎思楼", "修远楼", "明诚楼",
    "理工实验楼", "计算机实验楼", "光电实验楼", "制药实训楼",
    "第四教学楼", "第五教学楼", "教四", "教五", "艺术楼", "经管楼", "建工楼", "综合楼",
]

CAMPUS_VENUES_TRAIN = [
    "图书馆报告厅", "图书馆一楼报告厅", "图书馆二楼研讨室", "图书馆三楼电子阅览室",
    "学生活动中心大礼堂", "学生活动中心302", "学生活动中心多功能厅", "体育馆主馆",
    "体育馆副馆", "体育馆羽毛球馆", "田径场东门", "南区操场", "北区操场", "风雨操场",
    "行政楼308会议室", "学院会议室", "党建活动室", "团委办公室204", "音乐厅", "大礼堂",
    "学术报告厅", "国际会议中心", "创新创业中心205", "图文信息中心401", "校医院一楼",
    "一食堂门口", "中心广场", "学校东门集合点", "南门广场", "榕园宿舍楼下", "竹园宿管站",
]

CAMPUS_VENUES_VAL = [
    "图书馆学术报告厅", "大学生活动中心报告厅", "体育馆篮球场", "西区田径场",
    "办公楼502会议室", "校史馆门口", "二食堂广场", "科研楼报告厅", "创客空间301",
    "北门旗杆广场", "梅园宿舍一楼大厅", "学院党员之家",
]

OFFCAMPUS_VENUES_TRAIN = [
    "中山市博物馆和孙中山故居", "珠海市博物馆", "广东省博物馆", "省科技馆", "市科技馆",
    "革命历史纪念馆", "红色教育实践基地", "城市规划展览馆", "高新区创新实践基地",
    "软件产业园实训基地", "新能源产业园区", "人工智能科普展览馆", "海洋文化博物馆",
    "航空航天科技馆", "历史文化纪念馆", "市美术馆", "青年创业孵化基地", "生物医药产业园",
    "香洲区人民法院", "市第一人民医院", "横琴粤澳深度合作区展示厅", "港珠澳大桥展示馆",
]

OFFCAMPUS_VENUES_VAL = [
    "深圳市工业展览馆", "辛亥革命纪念馆和旧址", "海洋科技研学基地", "市自然博物馆",
    "智能制造示范基地", "岭南民俗文化馆", "市检察院法治教育基地", "大湾区科创中心",
]

COURSES_TRAIN = [
    "高等数学", "线性代数", "概率论与数理统计", "大学物理", "大学英语", "模拟电子技术",
    "数字电子技术", "电路分析", "数据结构", "操作系统", "计算机网络", "数据库原理",
    "微机原理", "信号与系统", "自动控制原理", "软件工程", "机器学习", "人工智能导论",
    "中国近现代史纲要", "马克思主义基本原理", "思想道德与法治", "离散数学", "编译原理",
    "嵌入式系统", "单片机原理", "Python程序设计", "C语言程序设计", "Java开发", "Web前端开发",
    "材料力学", "理论力学", "流体力学", "工程制图", "会计学基础", "宏观经济学", "管理学",
    "有机化学", "无机化学", "分析化学", "物理化学", "生物化学", "分子生物学", "细胞生物学",
    "人体解剖学", "生理学", "病理学", "药理学", "民法学", "刑法学", "宪法学", "行政法",
    "国际贸易实务", "市场营销学", "财务管理", "统计学", "计量经济学", "项目管理",
    "建筑设计基础", "结构力学", "土力学", "工程测量", "风景园林设计", "视觉传达设计",
    "新闻采访与写作", "传播学概论", "古代汉语", "现代汉语", "中国古代文学", "外国文学史",
    "日语精读", "商务英语视听说", "跨文化交际", "体育舞蹈", "大学心理健康教育", "形式与政策",
    "创新创业基础", "大学生职业生涯规划", "军事理论", "劳动教育",
]

COURSES_VAL = [
    "复变函数与积分变换", "数值分析", "数字信号处理", "通信原理", "计算机组成原理",
    "深度学习基础", "信息安全导论", "传感器与检测技术", "电磁场与电磁波", "运筹学",
    "微观经济学", "金融学概论", "毛泽东思想概论", "工程热力学", "量子力学基础",
    "临床诊断学", "经济法概论", "供应链管理", "城市规划原理", "影视后期制作",
    "法语入门", "教育心理学", "环境监测技术", "高分子材料学",
]

ORGANIZERS = [
    "中国近现代史教研室", "马克思主义学院", "计算机学院团委", "电子信息学院", "机电工程学院",
    "经济管理学院", "外国语学院", "法学院", "建筑与城乡规划学院", "生命科学学院",
    "药学院", "美术与设计学院", "教务处", "学生工作处", "校团委", "就业指导中心",
    "创新创业学院", "体育教学部", "图书馆", "宿管中心", "学院学生会", "年级辅导员",
    "本科生党支部", "人工智能教研室", "物理实验中心",
]

MEETINGS_TRAIN = [
    "年级大会", "主题班会", "团日活动", "期中班会", "期末诚信考试主题班会",
    "安全教育主题班会", "党支部大会", "团支部大会", "班委例会", "学生会例会",
    "社团换届大会", "暑期社会实践动员会", "毕业实习动员大会", "考研经验交流会",
    "就业指导推进会", "推免政策宣讲会", "小组项目讨论会", "项目进度推进会",
    "迎新晚会筹备会", "运动会动员会", "学风建设座谈会", "寝室长工作会议",
    "入党积极分子座谈会", "寒假返乡安全主题班会", "奖助学金评定民主评议会",
    "学院学生代表大会", "团支部组织生活会", "本科生导师见面会", "毕业设计动员会",
]

MEETINGS_VAL = [
    "大三学年年级大会", "文明宿舍创建班会", "暑期留校安全大会", "团支书联席会",
    "学科竞赛动员会", "大创项目中期推进会", "保研经验分享会", "班级心理团辅活动",
    "预备党员转正支部大会", "校企联合培养说明会",
]

LECTURES_TRAIN = [
    "启程·以赛赋能·预见未来讲座", "人工智能前沿技术讲座", "大创项目申报指导讲座",
    "互联网+大赛备赛指导讲座", "数学建模竞赛专题讲座", "职业生涯规划讲座",
    "图书馆文献检索专题讲座", "信息安全意识科普讲座", "名企秋招宣讲会",
    "华为校园技术宣讲会", "字节跳动校园宣讲", "学术论文写作规范讲座",
    "创新创业实战分享讲座", "心理健康专题报告", "法律风险防范讲座",
    "考研留学最新形势数据分析与名校规划", "金融科技与量化投资前沿报告",
    "公务员与选调生备考指导讲座", "雅思托福高分备考分享讲座", "专利撰写与知识产权讲座",
    "新能源与碳中和产业发展报告", "医药研发前沿学术讲座", "建筑遗产保护专题讲座",
]

LECTURES_VAL = [
    "大模型工程实践前沿讲座", "蓝桥杯算法竞赛备考讲座", "简历制作与面试技巧讲座",
    "低空经济发展趋势报告会", "腾讯校园招聘专场宣讲", "科研入门与文献阅读讲座",
    "海外名校硕士申请规划讲座", "集成电路芯片设计专题报告",
]

VOLUNTEER_TRAIN = [
    "招募搬宿舍志愿者", "招募迎新志愿者", "招募校运会志愿服务人员", "招募图书馆整理志愿者",
    "招募毕业典礼礼仪志愿者", "招募校园开放日志愿者", "招募无偿献血现场志愿者",
    "招募科普进社区志愿者", "招募学术会议会务志愿者", "招募防诈骗宣传志愿者",
    "招募科技节引导志愿者", "招募支教志愿团队成员", "招募双选会引导志愿者",
    "招募马拉松赛事志愿服务者", "招募社区义诊协助志愿者", "招募垃圾分类宣传志愿者",
]

VOLUNTEER_VAL = [
    "招募转专业宿舍搬迁志愿者", "招募校友返校接待志愿者", "招募校庆晚会后台志愿者",
    "招募敬老院关怀志愿服务者", "招募新生军训后勤志愿者",
]

LAB_TASKS_TRAIN = [
    "补实验一", "补实验二", "补实验三", "补实验四", "补实验五", "上机实验",
    "电路焊接实训", "示波器操作实验", "Linux环境配置上机", "数据库课程设计上机",
    "单片机调试实验", "传感器测量实验", "金工实习", "电工电子实训",
    "有机合成滴定实验", "显微镜切片观察实验", "CAD三维建模上机", "Matlab仿真实验",
    "网络路由交换配置实验", "语音识别上机调试",
]

LAB_TASKS_VAL = [
    "补实验六", "补做期末综合实验", "FPGA硬件验证实验", "网络协议抓包上机",
    "PLC控制实训", "数字逻辑电路仿真实验", "光谱分析实验", "嵌入式驱动调试上机",
]

HOMEWORK_TRAIN = [
    "提交实验报告", "上交课程论文", "提交小组PPT", "补交平时作业", "提交大作业源码",
    "提交实习周报", "上交社会实践报告", "提交开题报告初稿", "上传课程设计文档",
    "填写综合测评表", "提交奖学金申请材料", "上交入党思想汇报", "提交实验预习报告",
    "提交课堂笔记", "上传读书报告", "提交文献综述", "上交实习鉴定表", "提交调研问卷汇总",
]

HOMEWORK_VAL = [
    "提交期末课程总结报告", "上传项目演示视频", "补交第8章课后作业",
    "提交毕业设计中期检查表", "上交实验原始记录本", "填写选课意向问卷", "提交课程小论文",
]

COMPETITIONS_TRAIN = [
    "第四届全国大学生职业规划大赛", "第十六届蓝桥杯全国软件大赛", "全国大学生数学建模竞赛",
    "中国国际大学生创新大赛", "全国大学生电子设计竞赛", "挑战杯大学生课外学术科技作品竞赛",
    "全国大学生英语竞赛", "全国大学生机械创新设计大赛", "全国大学生智能汽车竞赛",
    "全国大学生统计建模大赛", "全国大学生电子商务三创赛", "全国大学生广告艺术大赛",
]

COMPETITIONS_VAL = [
    "第五届全国大学生算法设计大赛", "全国高校商业精英挑战赛", "广东省大学生机器人大赛",
    "全国大学生化工设计竞赛", "全国大学生结构设计竞赛",
]

ADMIN_TASKS_TRAIN = [
    "领取新学期教材", "新生入学体检", "毕业图像信息采集", "办理校园卡补卡",
    "核对四六级报名信息", "签字确认成绩单", "领取准考证", "参加普通话水平测试",
    "缴纳教材费", "体测身高体重肺活量测试", "办理缓考审批手续", "领取比赛获奖证书",
    "宿舍安全卫生大检查", "领取团员证与徽章", "学生证火车票优惠磁条充磁",
    "医保参保信息确认", "拍摄毕业寸照", "社团纳新面试", "学生会干事招新面试",
    "辩论赛初赛选拔", "迎新晚会节目彩排", "合唱比赛赛前联排",
]

ADMIN_TASKS_VAL = [
    "核对毕业生学籍信息", "领取实验服与护目镜", "参加体质健康补测",
    "提交贫困生认定申请表", "拍摄证件照采集", "礼仪队招新复试", "校园歌手大赛海选",
]

GREETINGS = [
    "", "", "", "@所有人 ", "@全体成员 ", "各位同学，", "各位同学：", "同学们好，",
    "亲爱的同学们，", "大家好，", "各位小伙伴，", "通知：", "【通知】", "【重要通知】",
    "【紧急通知】", "温馨提示：", "@所有人 各位同学，", "各位班长转告大家，", "转发辅导员通知：",
]

TAILS = [
    "", "", "", "，请准时到场", "，请准时参加", "，请提前10分钟入场并现场签到",
    "，请提前 15 分钟到场签到，遵守会场秩序", "，记得带学生证", "，记得带笔和笔记本",
    "，不要迟到", "，收到请回复", "，请互相转告", "，望周知", "，谢谢配合",
    "，逾期不候", "，务必按时完成", "，带好校园卡", "，请大家积极参加", "，穿运动鞋",
    "，带好2B铅笔和橡皮", "，请提前下载好资料",
]

EMOJIS = ["", "", "", "", "[抱拳]", "[玫瑰]", "[微笑]", "[强]", "[合十]", "[愉快]", "[加油]", "[OK]", "[拳头]"]

BACKGROUNDS = [
    "为保障转专业同学宿舍搬迁工作顺利进行，",
    "为确保本学期教学工作有序开展，",
    "为进一步加强学院学风建设，",
    "为做好本届学科竞赛备赛组织工作，",
    "为方便同学们了解最新政策动态，",
    "为了丰富同学们的课余文化生活，",
    "为顺利推进迎新志愿服务工作，",
    "根据学校教务处最新通知要求，",
    "因原教室临时安排其他考试，",
    "结合本学期教学进度与实际情况，",
    "为切实提升同学们的求职与升学竞争力，",
]

DISTRACTOR_PARAGRAPHS = [
    "今年是孙中山先生诞辰160周年，此前已有多个班级前往参观学习并反响热烈。",
    "本次实践研学旨在帮助大家深入了解历史文化，请提前做好出行准备并携带学生证。",
    "往返统一安排大巴，请各位同学准时集合，注意出行安全，不得擅自离队。",
    "本次活动计入第二课堂学分，未按时签退将无法录入成绩，请大家高度重视。",
    "去年的获奖团队也将到场分享经验，往届资料已上传至群文件供大家参考。",
    "如有特殊情况无法参加，须提前一天向辅导员提交书面请假条，否则按旷课处理。",
]

# ==================== 精确字符级 Span 构造器 ====================


class SpanBuilder:
    def __init__(self):
        self.parts: List[str] = []
        self.spans: List[Tuple[int, int, str]] = []
        self.pos = 0

    def add(self, text: str, label: str = "O") -> "SpanBuilder":
        if not text:
            return self
        start = self.pos
        self.parts.append(text)
        self.pos += len(text)
        if label != "O":
            self.spans.append((start, self.pos, label))
        return self

    def build(self, actionable: int, category: int) -> dict:
        text = "".join(self.parts)
        tags = [0] * len(text)
        for s, e, lbl in self.spans:
            if s >= e or s < 0 or e > len(text):
                continue
            b_id = TAG2ID[f"B-{lbl}"]
            i_id = TAG2ID[f"I-{lbl}"]
            while s < e and text[s].isspace():
                s += 1
            while e > s and text[e - 1].isspace():
                e -= 1
            if s >= e:
                continue
            tags[s] = b_id
            for k in range(s + 1, e):
                tags[k] = i_id
        return {
            "text": text,
            "tags": tags,
            "actionable": actionable,
            "category": category,
        }


def rand_room(rng: random.Random, buildings: List[str], specials: List[str]) -> str:
    mode = rng.random()
    if mode < 0.56:
        b = rng.choice(buildings)
        prefix = rng.choice(["", "", "", "A", "B", "C", "D", "E", "阶梯", "阶梯E", "阶梯D", "东", "西", "南", "北"])
        floor = rng.randint(1, 6)
        room = rng.randint(1, 24)
        sep = rng.choice(["", "", " ", "-"])
        suffix = rng.choice(["", "", "", "室", "教室"])
        return f"{b}{sep}{prefix}{floor}{room:02d}{suffix}"
    elif mode < 0.80:
        return rng.choice(specials)
    else:
        plat = rng.choice(["腾讯会议", "腾讯会议", "钉钉会议", "飞书会议", "Zoom会议", "雨课堂直播"])
        if plat != "雨课堂直播" and rng.random() < 0.85:
            a = rng.randint(100, 999)
            b = rng.randint(100, 999)
            c = rng.randint(100, 9999)
            sep = rng.choice(["-", " ", ""])
            joiner = rng.choice([" ", "：", ":"])
            return f"{plat}{joiner}{a}{sep}{b}{sep}{c}"
        return plat


def rand_time_expr(rng: random.Random, allow_period: bool = True, allow_range: bool = True, deadline: bool = False) -> str:
    colon = rng.choice([":", "："])

    d_mode = rng.random()
    if d_mode < 0.24:
        m = rng.randint(1, 12)
        d = rng.randint(1, 28)
        unit = rng.choice(["日", "号"])
        wd_paren = f"（周{rng.choice('一二三四五六日')}）" if rng.random() < 0.22 else (f"（星期{rng.choice('一二三四五六天')}）" if rng.random() < 0.12 else "")
        if rng.random() < 0.18:
            date_part = f"2026年{m}月{d}{unit}{wd_paren}"
        elif rng.random() < 0.72:
            date_part = f"{m}月{d}{unit}{wd_paren}"
        else:
            date_part = f"{m}{rng.choice(['.', '/'])}{d}"
    elif d_mode < 0.48:
        date_part = rng.choice(["今天", "明天", "后天", "大后天", "今晚", "明晚", "明早", "今早"])
    elif d_mode < 0.76:
        prefix = rng.choice(["本周", "这周", "下周", "周", "星期"])
        wd = rng.choice(["一", "二", "三", "四", "五", "六", "日", "天"])
        if rng.random() < 0.15:
            m = rng.randint(1, 12)
            d = rng.randint(1, 28)
            date_part = f"{prefix}{wd}{m}月{d}日"
        else:
            date_part = f"{prefix}{wd}"
    elif d_mode < 0.89:
        wk = rng.randint(1, 19)
        wd = rng.choice(["一", "二", "三", "四", "五", "六", "日"])
        date_part = f"第{wk}周周{wd}" if rng.random() < 0.75 else f"{wk}周星期{wd}"
    else:
        date_part = f"2026-{rng.randint(1,12):02d}-{rng.randint(1,28):02d}"

    has_tod_in_date = date_part in ("今晚", "明晚", "明早", "今早")

    if allow_period and not has_tod_in_date and rng.random() < 0.16:
        p1 = rng.choice([1, 3, 5, 7, 9])
        p2 = p1 + rng.choice([1, 2])
        tod = rng.choice(["", "上午", "下午", "晚上"]) if p1 >= 5 else rng.choice(["", "上午"])
        p_sep = rng.choice(["-", "~", "、"])
        return f"{date_part}{tod}{rng.choice(['第', ''])}{p1}{p_sep}{p2}节"

    if deadline and rng.random() < 0.48:
        clock = rng.choice([
            f"23{colon}59", f"18{colon}00", f"22{colon}00", f"12{colon}00", f"20{colon}00",
            "晚上10点", "晚上12点", "23点", "下午5点", "中午12点", "17:00",
        ])
        suffix = rng.choice(["前", "之前", "截止", ""])
        return f"{date_part}{rng.choice(['', ' '])}{clock}{suffix}"

    if allow_range and rng.random() < 0.26:
        h1 = rng.choice([8, 9, 10, 14, 15, 16, 18, 19])
        m1 = rng.choice([0, 30])
        h2 = min(22, h1 + rng.choice([1, 2, 3, 8]))
        m2 = m1
        r_sep = rng.choice(["-", "~", "至", "到"])
        return f"{date_part}{rng.choice(['', ' '])}{h1:02d}{colon}{m1:02d}{r_sep}{h2:02d}{colon}{m2:02d}"

    t_mode = rng.random()
    if t_mode < 0.36:
        h = rng.choice([8, 9, 10, 11, 14, 15, 16, 18, 19, 20, 21])
        m = rng.choice([0, 15, 30, 45])
        return f"{date_part}{rng.choice(['', ' '])}{h:02d}{colon}{m:02d}"
    elif t_mode < 0.74:
        if has_tod_in_date:
            tod = ""
            h_cn = rng.choice(["7", "8", "9", "七", "八", "九"])
        else:
            tod = rng.choice(["上午", "早上", "中午", "下午", "晚上", ""])
            h_cn = rng.choice(["8", "9", "10", "2", "3", "4", "7", "两", "三", "七", "八"])
        m_cn = rng.choice(["点", "点半", "点一刻", "点整", "点15分", "点30"])
        return f"{date_part}{tod}{h_cn}{m_cn}"
    else:
        if has_tod_in_date:
            return date_part
        return f"{date_part}{rng.choice(['上午', '下午', '晚上', '中午', ''])}"


# ==================== 20 类真实校园微信群通知生成器 ====================


def gen_structured_notice(rng: random.Random, is_val: bool) -> dict:
    buildings = BUILDINGS_VAL if is_val else BUILDINGS_TRAIN
    specials = CAMPUS_VENUES_VAL if is_val else CAMPUS_VENUES_TRAIN
    courses = COURSES_VAL if is_val else COURSES_TRAIN
    meetings = MEETINGS_VAL if is_val else MEETINGS_TRAIN
    lectures = LECTURES_VAL if is_val else LECTURES_TRAIN
    volunteers = VOLUNTEER_VAL if is_val else VOLUNTEER_TRAIN

    kind = rng.choice(["lecture", "meeting", "exam", "volunteer", "homework"])
    if kind == "lecture":
        title = rng.choice(lectures)
        cat = CAT_LECTURE
        k_time = rng.choice(["讲座时间", "时间", "活动时间"])
        k_loc = rng.choice(["讲座地点", "地点", "活动地点"])
        k_title = rng.choice(["讲座主题", "主题", "活动名称"])
    elif kind == "meeting":
        title = rng.choice(meetings)
        cat = CAT_MEETING
        k_time = rng.choice(["会议时间", "时间", "开会时间"])
        k_loc = rng.choice(["会议地点", "地点", "腾讯会议"])
        k_title = rng.choice(["会议主题", "主题", "事项"])
    elif kind == "exam":
        course = rng.choice(courses)
        title = f"{course}{rng.choice(['期末考试', '期中考试', '补考', '随堂测验'])}"
        cat = CAT_EXAM
        k_time = rng.choice(["考试时间", "时间"])
        k_loc = rng.choice(["考试地点", "考场", "地点"])
        k_title = rng.choice(["考试科目", "科目", "事项"])
    elif kind == "volunteer":
        title = rng.choice(volunteers)
        cat = CAT_VOLUNTEER
        k_time = rng.choice(["报名时间", "服务时间", "活动时间", "集合时间"])
        k_loc = rng.choice(["集合地点", "服务地点", "地点"])
        k_title = rng.choice(["活动主题", "主题"])
    else:
        course = rng.choice(courses)
        title = f"{course}{rng.choice(['大作业提交', '实验报告提交', '课程论文上交'])}"
        cat = CAT_HOMEWORK
        k_time = rng.choice(["截止时间", "提交时间", "截止日期"])
        k_loc = rng.choice(["提交地点", "地点"])
        k_title = rng.choice(["作业内容", "事项", "任务"])

    t_expr = rand_time_expr(rng, deadline=(kind == "homework"))
    loc = rand_room(rng, buildings, specials)
    colon = rng.choice(["：", ": "])
    sb = SpanBuilder()

    style = rng.random()
    if style < 0.34:
        lead = rng.choice(["以上是报名了", "以下是参加", "各位同学，关于", "通知："])
        if rng.random() < 0.5:
            sb.add(lead).add(rand_time_expr(rng, allow_period=False, allow_range=False)).add(" ")
        else:
            sb.add(lead)
        sb.add(title, "TITLE")
        sb.add(rng.choice(["名单", "通知", ""]))
        sb.add(rng.choice(["，请提前 10 分钟入场并现场签到，遵守会场秩序；\n", "，请准时参加。\n", "：\n"]))
        sb.add(f"{k_time}{colon}").add(t_expr, "TIME").add("\n")
        sb.add(f"{k_loc}{colon}").add(loc, "LOC")
    elif style < 0.66:
        if rng.random() < 0.72:
            sb.add(rng.choice(BACKGROUNDS)).add(rng.choice(["现", "特", ""]))
        sb.add(title, "TITLE").add("。\n")
        sb.add(f"{k_time}{colon}").add(t_expr, "TIME")
        if rng.random() < 0.65:
            sb.add(f"\n{k_loc}{colon}").add(loc, "LOC")
        if rng.random() < 0.6:
            sb.add(f"\n{rng.choice(['服务内容', '注意事项', '要求'])}{colon}")
            sb.add(rng.choice(["协助同学搬运行李、整理物品，配合完成相关工作。", "请携带学生证与签字笔，提前10分钟到达。", "请按要求完成并及时反馈。"]))
    else:
        if rng.random() < 0.5:
            sb.add(rng.choice(["【通知】\n", "【活动通知】\n", "@所有人 各位同学：\n"]))
        sb.add(f"{k_title}{colon}").add(title, "TITLE").add("\n")
        sb.add(f"{k_time}{colon}").add(t_expr, "TIME").add("\n")
        if kind != "homework" or rng.random() < 0.45:
            sb.add(f"{k_loc}{colon}").add(loc, "LOC")
        if rng.random() < 0.5:
            sb.add(f"\n备注{colon}{rng.choice(['请准时参加', '自带电脑', '提前上传PPT', '收到请回复'])}")

    sb.add(rng.choice(EMOJIS))
    return sb.build(actionable=1, category=cat)


def gen_colloquial_meeting_or_lecture(rng: random.Random, is_val: bool) -> dict:
    buildings = BUILDINGS_VAL if is_val else BUILDINGS_TRAIN
    specials = CAMPUS_VENUES_VAL if is_val else CAMPUS_VENUES_TRAIN
    is_lec = rng.random() < 0.45
    title = rng.choice(LECTURES_VAL if is_val else LECTURES_TRAIN) if is_lec else rng.choice(MEETINGS_VAL if is_val else MEETINGS_TRAIN)
    cat = CAT_LECTURE if is_lec else CAT_MEETING
    t_expr = rand_time_expr(rng)
    loc = rand_room(rng, buildings, specials)
    verb = rng.choice(["召开", "举行", "举办", "开", "参加", ""])
    prep = rng.choice(["在", "到", "去", "于", "前往"])

    sb = SpanBuilder()
    sb.add(rng.choice(GREETINGS))
    order = rng.random()
    if order < 0.45:
        sb.add(t_expr, "TIME").add(prep).add(loc, "LOC").add(verb).add(title, "TITLE")
    elif order < 0.78:
        sb.add(title, "TITLE").add(rng.choice(["定于", "将于", "改为", "安排在"])).add(t_expr, "TIME").add(rng.choice(["，", " "])).add(prep).add(loc, "LOC").add(rng.choice(["举行", "召开", "进行", ""]))
    else:
        sb.add(prep).add(loc, "LOC").add("，").add(t_expr, "TIME").add(verb).add(title, "TITLE")

    sb.add(rng.choice(TAILS)).add(rng.choice(EMOJIS))
    if rng.random() < 0.22:
        sb.add("。").add(rng.choice(CONSTRAINT_CLAUSES))
    return sb.build(actionable=1, category=cat)


def gen_lab_or_class_change(rng: random.Random, is_val: bool) -> dict:
    buildings = BUILDINGS_VAL if is_val else BUILDINGS_TRAIN
    specials = CAMPUS_VENUES_VAL if is_val else CAMPUS_VENUES_TRAIN
    courses = COURSES_VAL if is_val else COURSES_TRAIN
    labs = LAB_TASKS_VAL if is_val else LAB_TASKS_TRAIN

    t_expr = rand_time_expr(rng, allow_period=True)
    loc = rand_room(rng, buildings, specials)
    loc2 = rand_room(rng, buildings, specials)
    prep = rng.choice(["去", "到", "在", "前往"])

    sb = SpanBuilder()
    mode = rng.random()
    if mode < 0.42:
        cls_name = rng.choice(["1班", "2班", "3班", "4班", "信工1班", "软工2班", "自动化3班", ""])
        lab = rng.choice(labs)
        sb.add(cls_name).add(t_expr, "TIME").add(prep).add(loc, "LOC").add(lab, "TITLE")
        if rng.random() < 0.38:
            sb.add(f"，做完实验的同学回到{loc2}继续实践教学活动")
    elif mode < 0.74:
        course = rng.choice(courses)
        act = rng.choice(["上机实验", "补课", "实验课", "习题讲解课", "课程答疑"])
        sb.add(rng.choice(GREETINGS))
        sb.add(f"{course}{act}", "TITLE")
        sb.add(rng.choice(["定在", "改到", "时间"])).add(t_expr, "TIME").add(rng.choice(["，地点", "在", "去"])).add(loc, "LOC")
    else:
        course = rng.choice(courses)
        sb.add(rng.choice(GREETINGS))
        sb.add(f"{course}调课", "TITLE")
        sb.add(rng.choice(["至", "到", "改到"])).add(t_expr, "TIME").add(rng.choice(["，地点", " ", "，教室改在"])).add(loc, "LOC")

    sb.add(rng.choice(TAILS[:6])).add(rng.choice(EMOJIS))
    return sb.build(actionable=1, category=CAT_LAB)


def gen_homework_deadline(rng: random.Random, is_val: bool) -> dict:
    courses = COURSES_VAL if is_val else COURSES_TRAIN
    hws = HOMEWORK_VAL if is_val else HOMEWORK_TRAIN
    buildings = BUILDINGS_VAL if is_val else BUILDINGS_TRAIN
    specials = CAMPUS_VENUES_VAL if is_val else CAMPUS_VENUES_TRAIN

    course = rng.choice(courses) if rng.random() < 0.75 else ""
    hw = rng.choice(hws)
    title = f"{course}{hw}" if course and course not in hw else hw
    t_expr = rand_time_expr(rng, allow_period=False, allow_range=False, deadline=True)

    sb = SpanBuilder()
    sb.add(rng.choice(GREETINGS))
    mode = rng.random()
    if mode < 0.45:
        sb.add(rng.choice(["请大家在", "请各位同学于", "请于", ""])).add(t_expr, "TIME").add(rng.choice(["", "完成"])).add(title, "TITLE")
    elif mode < 0.8:
        sb.add(title, "TITLE").add(rng.choice(["截止到", "截止时间：", "请在", "最晚"])).add(t_expr, "TIME").add(rng.choice(["交到学习通", "发给学委", "提交", "上传雨课堂", ""]))
    else:
        # 口语文件命名提交作业（如图四）
        note_name = f"{rng.choice(courses)}{rng.choice(['笔记', '读书笔记', '实验报告', '课后作业', '课程心得', '小论文'])}"
        fmt = rng.choice(["word", "PDF", "Word文档", "压缩包", "PPT"])
        sb.add(note_name, "TITLE")
        sb.add(f"，大家以{fmt}的形式发给我，{fmt}文件以学号+姓名命名\n")
        sb.add(rng.choice(["提交时间：", "截止时间：", "上交时间："])).add(t_expr, "TIME")
        return sb.build(actionable=1, category=CAT_HOMEWORK)

    if rng.random() < 0.25:
        loc = rand_room(rng, buildings, specials)
        sb.add(rng.choice(["，纸质版交到", "，交至"])).add(loc, "LOC")

    sb.add(rng.choice(TAILS[:8])).add(rng.choice(EMOJIS))
    return sb.build(actionable=1, category=CAT_HOMEWORK)


def gen_exam_or_defense(rng: random.Random, is_val: bool) -> dict:
    courses = COURSES_VAL if is_val else COURSES_TRAIN
    buildings = BUILDINGS_VAL if is_val else BUILDINGS_TRAIN
    specials = CAMPUS_VENUES_VAL if is_val else CAMPUS_VENUES_TRAIN

    if rng.random() < 0.72:
        course = rng.choice(courses)
        exam_type = rng.choice(["期末考试", "期中考试", "补考", "缓考", "随堂测验", "机考", "口语考试"])
        title = f"{course}{exam_type}"
    else:
        title = rng.choice(["毕业设计开题答辩", "毕业论文中期答辩", "大创项目结题答辩", "课程设计现场答辩", "实习成果汇报答辩"])

    t_expr = rand_time_expr(rng, allow_period=False, allow_range=True)
    loc = rand_room(rng, buildings, specials)

    sb = SpanBuilder()
    sb.add(rng.choice(GREETINGS))
    if rng.random() < 0.55:
        sb.add(title, "TITLE").add(rng.choice(["安排在", "时间：", "定于", "改到"])).add(t_expr, "TIME").add(rng.choice(["，考场：", "，地点", "在", "，"])).add(loc, "LOC")
    else:
        sb.add(t_expr, "TIME").add(rng.choice(["在", "于"])).add(loc, "LOC").add(rng.choice(["进行", "开展", ""])).add(title, "TITLE")

    sb.add(rng.choice(["，请带好学生证和身份证", "，闭卷考试", "，可带无编程计算器", "，提前15分钟入场", "，提前上传PPT", ""])).add(rng.choice(EMOJIS))
    return sb.build(actionable=1, category=CAT_EXAM)


def gen_organizer_field_trip(rng: random.Random, is_val: bool) -> dict:
    offcampus = OFFCAMPUS_VENUES_VAL if is_val else OFFCAMPUS_VENUES_TRAIN
    cities = ["中山", "珠海", "广州", "深圳", "佛山", "横琴", "香洲区", "高新区", "松山湖", "南沙"]
    activities = [
        "实践研学", "中国近现代史实践研学", "红色文化研学", "企业参观见习", "专业认知实习",
        "思政课户外实践教学", "产业园区参访", "博物馆主题研学", "法治实践观摩",
    ] if not is_val else [
        "近代史研学实践", "科创企业参访活动", "科技馆校外研学", "历史文化考察实践",
    ]
    t_expr = rand_time_expr(rng, allow_period=False, allow_range=True)
    loc = rng.choice(offcampus)
    org = rng.choice(ORGANIZERS)
    act = rng.choice(activities)
    city = rng.choice(cities)

    sb = SpanBuilder()
    sb.add(rng.choice(["亲爱的同学们，", "各位同学，", "@所有人 各位同学："]))
    sb.add(org).add(rng.choice(["将于", "定于", "计划于"])).add(t_expr, "TIME")
    sb.add(rng.choice(["组织前往", "组织大家前往", "带领同学们前往"]))
    if rng.random() < 0.65:
        sb.add(f"位于{city}的")
    sb.add(loc, "LOC").add(rng.choice(["进行", "开展", "参加"])).add(act, "TITLE").add("。")
    if rng.random() < 0.72:
        sb.add("\n\n").add(rng.choice(DISTRACTOR_PARAGRAPHS))
    return sb.build(actionable=1, category=CAT_OTHER)


def gen_emoji_promo_lecture(rng: random.Random, is_val: bool) -> dict:
    buildings = BUILDINGS_VAL if is_val else BUILDINGS_TRAIN
    specials = CAMPUS_VENUES_VAL if is_val else CAMPUS_VENUES_TRAIN
    lectures = LECTURES_VAL if is_val else LECTURES_TRAIN

    badge = rng.choice(["【升学讲座】", "【考研讲座】", "【就业宣讲】", "【学术讲座】", "【竞赛宣讲】", "【留学沙龙】"])
    slogan = rng.choice(["重磅来袭！一战成硕，从这场讲座开始！", "干货满满，助力名校上岸！", "大咖亲临，机会难得！", "欢迎各位同学踊跃报名！"])
    theme = rng.choice(lectures)
    t_expr = rand_time_expr(rng, allow_period=False)
    loc = rand_room(rng, buildings, specials)
    colon = rng.choice(["：", ": "])

    sb = SpanBuilder()
    sb.add(rng.choice(["🎓 ", "📢 ", "🔥 ", ""])).add(badge).add(slogan).add("\n\n")
    sb.add(rng.choice(["📅 ", "⏰ ", ""])).add(f"时间{colon}").add(t_expr, "TIME").add("\n")
    sb.add(rng.choice(["📍 ", "📌 ", ""])).add(f"地点{colon}").add(loc, "LOC").add("\n")
    sb.add(rng.choice(["🎯 ", "✨ ", ""])).add(f"主题{colon}").add(theme, "TITLE")
    if rng.random() < 0.65:
        sb.add("\n本次讲座将深入剖析最新形势与备考规划，现场还有精美礼品相送！")
    return sb.build(actionable=1, category=CAT_LECTURE)


def gen_competition_notice(rng: random.Random, is_val: bool) -> dict:
    comps = COMPETITIONS_VAL if is_val else COMPETITIONS_TRAIN
    comp = rng.choice(comps)
    t_expr = rand_time_expr(rng, allow_period=False, allow_range=False, deadline=True)

    sb = SpanBuilder()
    sb.add(rng.choice(["各位同学：\n现将", "通知：\n关于", "@所有人 现将"]))
    sb.add(comp, "TITLE")
    sb.add(rng.choice(["我院相关安排通知给大家，请认真阅读、按要求完成：\n", "校内选拔赛安排通知如下：\n"]))
    sb.add(rng.choice(["一、全员线上报名\n", "一、作品提交阶段\n"]))
    sb.add(rng.choice(["报名截止时间：", "请在", "最晚于"])).add(t_expr, "TIME").add(rng.choice(["前完成系统报名。", "截止报名。", "完成材料提交。"]))
    return sb.build(actionable=1, category=CAT_OTHER)


def gen_solitaire_or_ultra_short(rng: random.Random, is_val: bool) -> dict:
    """微信群 #接龙 或 超短口语群消息（如「明早八点B201补考高数」）。"""
    buildings = BUILDINGS_VAL if is_val else BUILDINGS_TRAIN
    specials = CAMPUS_VENUES_VAL if is_val else CAMPUS_VENUES_TRAIN
    tasks = ADMIN_TASKS_VAL if is_val else ADMIN_TASKS_TRAIN
    courses = COURSES_VAL if is_val else COURSES_TRAIN
    t_expr = rand_time_expr(rng, allow_period=True)
    loc = rand_room(rng, buildings, specials)

    sb = SpanBuilder()
    if rng.random() < 0.5:
        title = rng.choice(tasks)
        sb.add("#接龙\n").add(t_expr, "TIME").add(rng.choice(["在", "去", "到"])).add(loc, "LOC").add(title, "TITLE").add("报名")
        sb.add("\n\n1. 张三\n2. 李四\n3. 王五")
        return sb.build(actionable=1, category=CAT_OTHER)
    else:
        # 超短口语
        if rng.random() < 0.5:
            course = rng.choice(courses)
            act = rng.choice(["补考", "测验", "答疑", "补课", "实验"])
            sb.add(t_expr, "TIME").add(rng.choice([" ", "在", "去"])).add(loc, "LOC").add(f"{act}{course}", "TITLE")
            return sb.build(actionable=1, category=CAT_EXAM if act in ("补考", "测验") else CAT_LAB)
        else:
            title = rng.choice(tasks)
            sb.add(t_expr, "TIME").add(rng.choice([" ", "到", "去"])).add(loc, "LOC").add(title, "TITLE")
            return sb.build(actionable=1, category=CAT_OTHER)


def gen_admin_or_other(rng: random.Random, is_val: bool) -> dict:
    tasks = ADMIN_TASKS_VAL if is_val else ADMIN_TASKS_TRAIN
    buildings = BUILDINGS_VAL if is_val else BUILDINGS_TRAIN
    specials = CAMPUS_VENUES_VAL if is_val else CAMPUS_VENUES_TRAIN

    title = rng.choice(tasks)
    t_expr = rand_time_expr(rng, allow_period=False)
    loc = rand_room(rng, buildings, specials)

    sb = SpanBuilder()
    sb.add(rng.choice(GREETINGS))
    if rng.random() < 0.55:
        sb.add(t_expr, "TIME").add(rng.choice(["到", "去", "在"])).add(loc, "LOC").add(title, "TITLE")
    else:
        sb.add(title, "TITLE").add("，时间").add(t_expr, "TIME")
        if rng.random() < 0.72:
            sb.add("，地点").add(loc, "LOC")
    sb.add(rng.choice(TAILS)).add(rng.choice(EMOJIS))
    return sb.build(actionable=1, category=CAT_OTHER)


TEACHER_SURNAMES = list("李王张刘陈杨黄赵周吴徐孙马朱胡郭何高林罗郑梁谢宋唐许邓冯韩曹曾彭萧蔡潘田董袁于余叶蒋杜苏魏程吕丁沈任姚卢傅钟姜崔谭廖范汪陆金石戴贾韦夏邱方侯邹熊孟秦白江阎薛尹段雷黎史龙陶贺顾毛郝龚邵万钱严覃武戚莫孔向常")
TEACHER_GIVEN_CHARS = list("明华强伟芳敏静丽娟磊军洋勇艳杰涛超秀霞平刚桂英建国志勇晓梅玉兰建华文博思远嘉豪梓涵雨欣子墨诗涵宇轩浩然子涵瑞雪晨曦文静永强雪梅海燕国强振华晓东亚男俊杰佳琪淑芬建军德明启明志强美玲")


def rand_person_name(rng: random.Random) -> str:
    s = rng.choice(TEACHER_SURNAMES)
    if rng.random() < 0.78:
        return s + rng.choice(TEACHER_GIVEN_CHARS) + rng.choice(TEACHER_GIVEN_CHARS)
    return s + rng.choice(TEACHER_GIVEN_CHARS)


CONSTRAINT_CLAUSES = [
    "本次活动不设置统一服装，报名师生可自行做服装搭配，也可以穿往年服装，需注意将号码牌粘贴在腹前醒目位置。",
    "本次比赛不收取任何报名费用，严禁抄袭或代考，一经发现取消评奖资格。",
    "请勿携带手机及智能手表进入考场，违者按违纪处理。",
    "本次讲座无需提前领票，先到先得，请保持手机静音。",
    "如遇恶劣天气活动将顺延举行，具体另行通知。",
    "无需重复提交纸质版材料，电子版提交成功即可。",
    "请穿着浅色上衣及运动鞋参加，切勿穿拖鞋或高跟鞋。",
    "未在规定时间内签退者将不计入第二课堂学时，请务必留意。",
    "可自带笔记本电脑和电源插座，现场不统一提供设备。",
    "需注意将参赛证佩戴在胸前醒目位置，凭有效证件入场。",
]

SPORTS_CULTURE_TRAIN = [
    ("荧光夜跑", "秋季荧光夜跑活动", "荧光手环", "开跑"),
    ("校园马拉松", "校园迷你马拉松比赛", "参赛号码布", "鸣枪开跑"),
    ("趣味运动会", "春季趣味运动会", "入场券", "开幕"),
    ("校运会", "第二十届田径运动会", "运动员号码牌", "开赛"),
    ("定向越野", "校园定向越野挑战赛", "打卡指卡", "发枪"),
    ("歌手大赛", "十佳歌手大赛总决赛", "观众入场券", "开演"),
    ("迎新晚会", "青春逐梦迎新晚会", "演职人员工作证", "拉开帷幕"),
    ("草坪音乐节", "初夏草坪音乐节", "荧光棒和手环", "开唱"),
    ("辩论赛", "新生杯辩论赛决赛", "选手胸牌", "开赛"),
    ("篮球联赛", "学院杯篮球联赛开幕式", "球队号码服", "开打"),
    ("羽毛球赛", "羽林争霸羽毛球公开赛", "参赛证", "开赛"),
    ("社团巡礼", "百团大战社团文化节", "游园集章卡", "启幕"),
]

SPORTS_CULTURE_VAL = [
    ("越野跑", "冬季校园越野跑活动", "参赛芯片", "开跑"),
    ("合唱比赛", "一二·九大合唱比赛", "演出徽章", "开赛"),
    ("街舞大赛", "校园街舞争霸赛", "入场手环", "开演"),
    ("乒乓球赛", "国球杯乒乓球锦标赛", "比赛胸牌", "开打"),
    ("摄影展", "光影青春校园摄影展", "观展手册", "开展"),
]


def gen_pickup_and_event_notice(rng: random.Random, is_val: bool) -> dict:
    """
    混合双动作 + 找某老师领物 + 否定/着装约束从句长通知（精准覆盖复杂真实群通知结构）：
    例如：以上是XX报名名单，请以上同学到实验楼325找李某老师领取号码牌，XX活动将于本周六上午开跑，本次XX不设置统一服装…
    """
    buildings = BUILDINGS_VAL if is_val else BUILDINGS_TRAIN
    specials = CAMPUS_VENUES_VAL if is_val else CAMPUS_VENUES_TRAIN
    pool = SPORTS_CULTURE_VAL if is_val else SPORTS_CULTURE_TRAIN

    short_name, full_event, item, start_verb = rng.choice(pool)
    loc = rand_room(rng, buildings, specials)
    person = rand_person_name(rng)
    role = rng.choice(["老师", "辅导员", "助理", "学姐", "学长"])
    t_expr = rand_time_expr(rng, allow_period=False, allow_range=False)

    sb = SpanBuilder()
    mode = rng.random()
    if mode < 0.62:
        sb.add(f"以上是{short_name}报名名单，请以上同学到").add(loc, "LOC")
        sb.add(f"找{person}{role}领取{item}，")
        sb.add(full_event, "TITLE").add(rng.choice(["将于", "定于", "计划于"]))
        sb.add(t_expr, "TIME").add(f"{start_verb}，")
        sb.add(rng.choice(CONSTRAINT_CLAUSES))
        return sb.build(actionable=1, category=CAT_OTHER)
    else:
        # 纯找老师领物 / 办手续通知
        action = rng.choice([f"领取{item}", f"领取{short_name}物资", "签字确认表格", "提交纸质报名表", "核对参赛信息"])
        sb.add(rng.choice(GREETINGS))
        sb.add(rng.choice(["请相关同学于", "请名单中的同学", "请于"])).add(t_expr, "TIME")
        sb.add(rng.choice(["到", "去"])).add(loc, "LOC")
        sb.add(f"找{person}{role}").add(action, "TITLE").add("。")
        if rng.random() < 0.55:
            sb.add(rng.choice(CONSTRAINT_CLAUSES))
        return sb.build(actionable=1, category=CAT_OTHER)


def gen_negative_chat(rng: random.Random, is_val: bool) -> dict:
    """高难负样本：包含闲聊、问句、快递单号、网址、以及带日期/教学楼名称的非通知闲聊！"""
    courses = COURSES_VAL if is_val else COURSES_TRAIN
    buildings = BUILDINGS_VAL if is_val else BUILDINGS_TRAIN
    course = rng.choice(courses)
    bldg = rng.choice(buildings)
    templates = [
        "好的收到",
        "收到谢谢老师[抱拳]",
        "辛苦班长了[玫瑰]",
        "明白，谢谢通知",
        "请问PPT发群里了吗？",
        "有没有同学捡到一张校园卡",
        "今天食堂二楼的烤盘饭好好吃",
        "哈哈哈笑死我了",
        "https://pan.baidu.com/s/1AbCdEfGhIjK",
        "SF1498273645123",
        "YT8827364519023",
        f"有人有{course}的历年真题吗",
        f"刚才在{bldg}门口看到一只橘猫",
        f"昨天在{bldg}忘拿雨伞了，有人看到吗",
        f"请问明天上午{course}课点名了吗",
        f"11月24日那场讲座有录屏回放吗？",
        "明天天气预报说下午有雨，大家出门记得带伞",
        "周末有没有一起拼车去高铁站的",
        "这题选B还是选C呀，有没有大佬讲一下",
        "已经提交完了[OK]",
        "1",
        "收到+1",
        "祝大家期末门门高分！[加油]",
        "老师请问平时成绩怎么算的呀",
        "刚才那个文件打不开，麻烦重发一下",
        "谢谢学委，已填写完毕",
        "明天早八好困啊，不想起床",
        "下周五放假你们打算去哪玩呀",
        "外卖放宿舍楼下架子上了",
        "菜鸟驿站取件码 3-2-4018",
        "今晚一起开黑打两把吗",
    ]
    text = rng.choice(templates)
    if rng.random() < 0.35:
        text += rng.choice(["", "！", "。", "[微笑]", "[抱拳]"])
    return SpanBuilder().add(text).build(actionable=0, category=CAT_OTHER)


def generate_split(count: int, seed: int, is_val: bool) -> List[dict]:
    rng = random.Random(seed)
    rows = []
    generators = [
        (0.14, gen_structured_notice),
        (0.12, gen_colloquial_meeting_or_lecture),
        (0.10, gen_lab_or_class_change),
        (0.12, gen_homework_deadline),
        (0.09, gen_exam_or_defense),
        (0.06, gen_organizer_field_trip),
        (0.06, gen_emoji_promo_lecture),
        (0.05, gen_competition_notice),
        (0.05, gen_solitaire_or_ultra_short),
        (0.08, gen_pickup_and_event_notice),
        (0.03, gen_admin_or_other),
        (0.10, gen_negative_chat),
    ]
    cum = []
    acc = 0.0
    for w, fn in generators:
        acc += w
        cum.append((acc, fn))

    for _ in range(count):
        r = rng.random()
        fn = cum[-1][1]
        for th, candidate in cum:
            if r <= th:
                fn = candidate
                break
        sample = fn(rng, is_val)
        if 2 <= len(sample["text"]) <= 360:
            rows.append(sample)
    return rows


def main():
    out_dir = os.path.join(os.path.dirname(__file__), "data")
    os.makedirs(out_dir, exist_ok=True)

    train_rows = generate_split(40000, seed=2026122904, is_val=False)
    val_rows = generate_split(4000, seed=2027010104, is_val=True)

    train_path = os.path.join(out_dir, "train.jsonl")
    val_path = os.path.join(out_dir, "val.jsonl")

    with open(train_path, "w", encoding="utf-8") as f:
        for row in train_rows:
            f.write(json.dumps(row, ensure_ascii=False) + "\n")

    with open(val_path, "w", encoding="utf-8") as f:
        for row in val_rows:
            f.write(json.dumps(row, ensure_ascii=False) + "\n")

    print(f"Generated train={len(train_rows)} ({train_path}), val={len(val_rows)} ({val_path})")


if __name__ == "__main__":
    main()
