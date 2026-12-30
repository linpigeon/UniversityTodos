using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UniversityTodos.Services;

namespace UniversityTodos.Desktop;

/// <summary>
/// 学习通任务点在线自检（<c>--cxcheck</c>）。
/// <para>
/// 用本机已保存的学习通会话真实跑一遍「课程列表 → 逐课任务点」，
/// 打印每门课的未完成任务点数与明细。
/// 存在的理由：任务点的解析口径（只算叶子、防父层汇总重复计数）只有对着
/// **真实页面**才能确认；离线用例用的是手写样本，验不出选择器是否还对得上线上结构。
/// </para>
/// <para>
/// 只读：不修改任何远端状态。会话来自 DPAPI 加密的 chaoxing-session.json。
/// </para>
/// </summary>
internal static class ChaoxingCheck
{
    public static int Run()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        try
        {
            var store = new ChaoxingSessionStore();
            var session = store.LoadAsync().GetAwaiter().GetResult();
            if (session is not { HasValue: true })
            {
                Console.WriteLine($"会话文件无有效登录态：{store.Location}");
                Console.WriteLine("请先在应用里登录学习通，再运行本自检。");
                return 3;
            }

            Console.WriteLine($"会话：{store.Location}（{session.CookieHeader!.Length} 字符）");
            Console.WriteLine("开始同步课程任务点…");

            var progress = new Progress<string>(s => Console.WriteLine("  " + s));
            var (courses, warnings) = ChaoxingSyncService
                .SyncCoursesAsync(session.CookieHeader!, progress)
                .GetAwaiter().GetResult();

            Console.WriteLine();
            Console.WriteLine("=== 课程未完成任务点 ===");
            var withPending = 0;
            var total = 0;
            foreach (var c in courses.OrderByDescending(c => c.PendingTaskPoints))
            {
                total += c.PendingTaskPoints;
                if (c.PendingTaskPoints > 0) withPending++;
                var retire = c.IsRetired ? " [已结课]" : string.Empty;
                Console.WriteLine($"  {c.PendingTaskPoints,4}  {c.CourseName}（{c.ClazzName}）{retire}");
                foreach (var l in c.Leaves)
                    Console.WriteLine($"          {l.ChapterNumber,8} {l.Name}  +{l.PendingCount}");
            }

            Console.WriteLine();
            Console.WriteLine($"  课程数 {courses.Count}；有未完成任务点的 {withPending} 门；任务点合计 {total}");
            if (warnings.Count > 0)
            {
                Console.WriteLine("  警告：");
                foreach (var w in warnings) Console.WriteLine("    " + w);
            }

            // 失败条件：一门课都没读到（说明课程列表或解析坏了）。
            if (courses.Count == 0)
            {
                Console.WriteLine("结论：没有读到任何课程 ✗");
                return 4;
            }

            Console.WriteLine("结论：课程与任务点读取正常 ✓");
            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"自检异常：{ex.GetType().Name}: {ex.Message}");
            return 5;
        }
    }

    /// <summary>只读诊断：检查真实学习通课程资料的根目录与一/二级子文件夹结构。</summary>
    public static int RunMaterialsCheck()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        try
        {
            var store = new ChaoxingSessionStore();
            var session = store.LoadAsync().GetAwaiter().GetResult();
            if (session is not { HasValue: true })
            {
                Console.WriteLine("未找到有效的学习通登录会话。");
                return 3;
            }

            using var api = new ChaoxingApiClient(session.CookieHeader!);
            var courses = api.GetCoursesAsync().GetAwaiter().GetResult();
            Console.WriteLine($"课程总数：{courses.Count}（未结课 {courses.Count(c => !c.IsRetired)}）");

            var checkedWithFolders = 0;
            foreach (var c in courses.OrderBy(x => x.IsRetired ? 1 : 0))
            {
                var root = api.GetCourseMaterialsAsync(c.CourseId, c.ClazzId, c.PersonId).GetAwaiter().GetResult();
                var folders = root.Items.Where(i => i.IsFolder).ToList();
                var files = root.Items.Where(i => !i.IsFolder).ToList();
                if (root.Items.Count == 0) continue;

                Console.WriteLine($"\n[课程] {c.CourseName} (cid={c.CourseId}, clazz={c.ClazzId}) -> 根项={root.Items.Count} (文件夹={folders.Count}, 文件={files.Count})");
                foreach (var f in folders.Take(3))
                {
                    Console.WriteLine($"  [L1 文件夹] id={f.DataId} name={f.Name} uploader={f.Uploader} time={f.UploadTimeText}");
                    var lvl1 = api.GetCourseMaterialsAsync(
                        c.CourseId, c.ClazzId, c.PersonId,
                        folderId: f.DataId, folderName: f.Name, folderEnc: f.Enc,
                        cachedCourseDataUrl: root.CourseDataBaseUrl, pageEnc: root.PageEnc).GetAwaiter().GetResult();
                    var lvl1Folders = lvl1.Items.Where(i => i.IsFolder).ToList();
                    var lvl1Files = lvl1.Items.Where(i => !i.IsFolder).ToList();
                    Console.WriteLine($"    -> L1 内部: 总={lvl1.Items.Count} (子文件夹={lvl1Folders.Count}, 文件={lvl1Files.Count})");
                    foreach (var it in lvl1.Items.Take(5))
                        Console.WriteLine($"       [{(it.IsFolder ? "DIR" : it.FileExtension)}] {it.Name} ({it.SizeText})");

                    foreach (var sub in lvl1Folders.Take(2))
                    {
                        var lvl2 = api.GetCourseMaterialsAsync(
                            c.CourseId, c.ClazzId, c.PersonId,
                            folderId: sub.DataId, folderName: sub.Name, folderEnc: sub.Enc,
                            cachedCourseDataUrl: lvl1.CourseDataBaseUrl ?? root.CourseDataBaseUrl,
                            pageEnc: lvl1.PageEnc ?? root.PageEnc).GetAwaiter().GetResult();
                        Console.WriteLine($"      -> [L2 文件夹] {sub.Name} 内部: 总={lvl2.Items.Count} (子文件夹={lvl2.Items.Count(i => i.IsFolder)}, 文件={lvl2.Items.Count(i => !i.IsFolder)})");
                        foreach (var it2 in lvl2.Items.Take(4))
                            Console.WriteLine($"         [{(it2.IsFolder ? "DIR" : it2.FileExtension)}] {it2.Name} ({it2.SizeText})");
                    }
                }

                if (folders.Count > 0)
                {
                    checkedWithFolders++;
                    if (checkedWithFolders >= 2) break;
                }
            }

            if (checkedWithFolders == 0)
                Console.WriteLine("\n提示：前序课程均未检测到文件夹，继续检查第一个有资料的课程原始 HTML。");

            return 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"资料诊断异常：{ex.GetType().Name}: {ex.Message}");
            return 5;
        }
    }
}
