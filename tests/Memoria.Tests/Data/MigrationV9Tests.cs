using Dapper;
using FluentAssertions;
using Memoria.Core.Data;
using Memoria.Core.Models;

namespace Memoria.Tests.Data;

public class MigrationV9Tests
{
    [Fact]
    public void V9_ProjectsLegacyMetadataWithoutLosingIdsContentsOrCompletion_AndIsIdempotent()
    {
        using var db = new TestDb();
        var noteId = new NoteRepository(db.Factory).Create(new Note { Type = NoteType.Checklist, LogDate = new(2026, 11, 20) });
        var repository = new ChecklistRepository(db.Factory);
        var completed = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.FromHours(9));
        var item = new ChecklistItem
        {
            NoteId = noteId, Kind = ItemKind.Task, Text = "[10:30 ~ 11:00] [김대리] 대학원 활동일지",
            ClientId = 1, IsManual = true, Done = true, DoneAt = completed, SortOrder = 7,
        };
        repository.AddItem(item);
        repository.AddItem(new ChecklistItem { NoteId = noteId, Kind = ItemKind.Issue, Text = "  [박대리] 교육 실습 회의  " });
        lock (db.Factory.WriteSync)
        {
            db.Factory.Write.Execute("ALTER TABLE checklist_items DROP COLUMN work_start_time; ALTER TABLE checklist_items DROP COLUMN work_end_time; ALTER TABLE checklist_items DROP COLUMN is_university; DELETE FROM _migrations WHERE version = 9; PRAGMA user_version = 8;");
        }
        var initializer = new DatabaseInitializer(db.Factory);
        initializer.EnsureReady();
        initializer.EnsureReady();
        var migrated = repository.GetByNote(noteId).Single(i => i.Id == item.Id);
        migrated.Text.Should().Be("[김대리] 대학원 활동일지");
        migrated.WorkStartTime.Should().Be("10:30");
        migrated.WorkEndTime.Should().Be("11:00");
        migrated.IsUniversity.Should().BeTrue();
        migrated.NoteId.Should().Be(noteId);
        migrated.ClientId.Should().Be(item.ClientId);
        migrated.IsManual.Should().BeTrue();
        migrated.Done.Should().BeTrue();
        migrated.DoneAt.Should().Be(completed);
        migrated.SortOrder.Should().Be(7);
        migrated.CreatedAt.Should().Be(item.CreatedAt);
        migrated.UpdatedAt.Should().Be(item.UpdatedAt);
        var ordinary = repository.GetByNote(noteId).Single(i => i.Id != item.Id);
        ordinary.Text.Should().Be("  [박대리] 교육 실습 회의  ");
        ordinary.IsUniversity.Should().BeFalse();
        ordinary.WorkStartTime.Should().BeNull();
        ordinary.WorkEndTime.Should().BeNull();
        using var connection = db.Factory.Open();
        connection.ExecuteScalar<long>("PRAGMA user_version;").Should().Be(9);
        connection.ExecuteScalar<int>("SELECT COUNT(*) FROM _migrations WHERE version = 9;").Should().Be(1);
        connection.ExecuteScalar<string>("SELECT items FROM notes_fts WHERE rowid = @noteId;", new { noteId })
            .Should().Contain("[김대리] 대학원 활동일지").And.NotContain("10:30");
    }

    [Fact]
    public void V9_RerunWithExistingColumns_PreservesExplicitMetadata()
    {
        using var db = new TestDb();
        var noteId = new NoteRepository(db.Factory).Create(new Note { Type = NoteType.Checklist });
        var repository = new ChecklistRepository(db.Factory);
        repository.AddItem(new ChecklistItem
        {
            NoteId = noteId, Text = "업무", WorkStartTime = "09:00", WorkEndTime = "10:00", IsUniversity = true,
        });
        lock (db.Factory.WriteSync)
            db.Factory.Write.Execute("DELETE FROM _migrations WHERE version = 9; PRAGMA user_version = 8;");
        new DatabaseInitializer(db.Factory).EnsureReady();
        var item = repository.GetByNote(noteId).Single();
        item.WorkStartTime.Should().Be("09:00");
        item.WorkEndTime.Should().Be("10:00");
        item.IsUniversity.Should().BeTrue();
    }
    [Fact]
    public void V9_FailureRollsBackColumnsContentAndVersion_AndCanRetry()
    {
        using var db = new TestDb();
        var noteId = new NoteRepository(db.Factory).Create(new Note { Type = NoteType.Checklist });
        var items = new ChecklistRepository(db.Factory);
        items.AddItem(new ChecklistItem { NoteId = noteId, Text = "[10:30 ~ 11:00] 업무" });
        lock (db.Factory.WriteSync)
            db.Factory.Write.Execute("""
                ALTER TABLE checklist_items DROP COLUMN work_start_time;
                ALTER TABLE checklist_items DROP COLUMN work_end_time;
                ALTER TABLE checklist_items DROP COLUMN is_university;
                DELETE FROM _migrations WHERE version = 9;
                PRAGMA user_version = 8;
                CREATE TRIGGER block_v9 BEFORE UPDATE OF text ON checklist_items BEGIN
                    SELECT RAISE(ABORT, 'migration blocked');
                END;
                """);
        var initializer = new DatabaseInitializer(db.Factory);
        Action migrate = () => initializer.EnsureReady();
        migrate.Should().Throw<Microsoft.Data.Sqlite.SqliteException>();
        using (var connection = db.Factory.Open())
        {
            connection.ExecuteScalar<long>("PRAGMA user_version;").Should().Be(8);
            connection.ExecuteScalar<int>("SELECT COUNT(*) FROM pragma_table_info('checklist_items') WHERE name = 'work_start_time';")
                .Should().Be(0);
            connection.ExecuteScalar<string>("SELECT text FROM checklist_items;").Should().Be("[10:30 ~ 11:00] 업무");
            connection.ExecuteScalar<int>("SELECT COUNT(*) FROM _migrations WHERE version = 9;").Should().Be(0);
        }
        lock (db.Factory.WriteSync)
            db.Factory.Write.Execute("DROP TRIGGER block_v9;");
        initializer.EnsureReady();
        items.GetByNote(noteId).Single().WorkStartTime.Should().Be("10:30");
    }

}
