using System.Collections.Generic;
using System.Linq;
using UniversityTodos.Models;
using UniversityTodos.ViewModels;

namespace UniversityTodos.Services;

internal sealed record TodoCacheReconciliation(
    IReadOnlyList<TodoItemViewModel> Items,
    int ReusedCount);

internal static class TodoCacheCoordinator
{
    public static TodoCacheReconciliation Reconcile(
        IReadOnlyList<TodoItemViewModel> current,
        SyncResult result,
        IReadOnlyList<TodoItem> manualTodos,
        LocalState localState,
        IReadOnlyList<ExamInfo>? examItems = null)
    {
        var existing = current
            .GroupBy(i => i.Id)
            .ToDictionary(g => g.Key, g => g.First());
        var projectedExams = examItems is { Count: > 0 }
            ? ExamTodoProjector.Project(examItems, System.DateTimeOffset.Now)
            : [];
        var models = result.Homework
            .Concat(result.Announcements)
            .Concat(manualTodos)
            .Concat(projectedExams);
        var items = new List<TodoItemViewModel>();
        var reused = 0;

        foreach (var model in models)
        {
            var isDone = model.Kind == TodoKind.Announcement
                ? localState.ReadAnnouncements.Contains(model.Id) || model.IsRead
                : localState.Done.Contains(model.Id);

            if (existing.TryGetValue(model.Id, out var item)
                && (ReferenceEquals(item.Model, model) || Equivalent(item.Model, model)))
            {
                if (ReferenceEquals(item.Model, model)) item.RefreshModelBindings();
                item.IsDone = isDone;
                item.IsStarred = localState.Starred.Contains(model.Id);
                item.InMyDay = localState.InMyDay.Contains(model.Id);
                items.Add(item);
                reused++;
                continue;
            }

            var replacement = new TodoItemViewModel(model)
            {
                IsDone = isDone,
                IsStarred = localState.Starred.Contains(model.Id),
                InMyDay = localState.InMyDay.Contains(model.Id),
            };
            if (existing.TryGetValue(model.Id, out var previous))
                replacement.IsSelected = previous.IsSelected;
            items.Add(replacement);
        }

        return new TodoCacheReconciliation(items, reused);
    }

    internal static bool Equivalent(TodoItem left, TodoItem right) =>
        left.Id == right.Id
        && left.Kind == right.Kind
        && left.Title == right.Title
        && left.CourseName == right.CourseName
        && left.Subject == right.Subject
        && left.ClassroomId == right.ClassroomId
        && left.DueAt == right.DueAt
        && left.DeadlineAnchor == right.DeadlineAnchor
        && left.RemainingAtSync == right.RemainingAtSync
        && left.PublishedAt == right.PublishedAt
        && left.EndAt == right.EndAt
        && left.Location == right.Location
        && left.Status == right.Status
        && left.PlatformStatusText == right.PlatformStatusText
        && left.Done == right.Done
        && left.Total == right.Total
        && left.Score == right.Score
        && left.SourceUrl == right.SourceUrl
        && left.NoticeId == right.NoticeId
        && left.Priority == right.Priority
        && left.Tags.SequenceEqual(right.Tags)
        && left.Note == right.Note
        && left.DetailLoaded == right.DetailLoaded
        && AttachmentsEqual(left.Attachments, right.Attachments)
        && left.RemindAt == right.RemindAt
        && left.IsRead == right.IsRead;

    private static bool AttachmentsEqual(List<TodoAttachment>? left, List<TodoAttachment>? right)
    {
        var lc = left?.Count ?? 0;
        var rc = right?.Count ?? 0;
        if (lc != rc) return false;
        if (lc == 0) return true;
        for (var i = 0; i < lc; i++)
        {
            if (!left![i].ValueEquals(right![i])) return false;
        }
        return true;
    }
}
