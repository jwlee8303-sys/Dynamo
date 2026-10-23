using System.Data;
using System.IO;
using System.Text.Json;
using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Dynamo;
using Microsoft.Data.Sqlite;

static class ValidationChecks
{
    static int count;
    static void Assert(bool value, string reason) { count++; if (!value) throw new Exception(reason); }
    static void Fails(Action action, string reason) { try { action(); } catch { count++; return; } throw new Exception(reason); }
    static object? Sql(DatabaseManager db, string text) => db.Execute(c => { using var cmd = c.CreateCommand(); cmd.CommandText = text; return cmd.ExecuteScalar(); });
    static string Dump(DatabaseManager db) => db.Execute(c =>
    {
        var rows = new List<string>();
        foreach (var table in new[] { "DiaryRecords", "FieldValues", "RecordChangeHistory" })
        {
            using var command = c.CreateCommand(); command.CommandText = "SELECT * FROM " + table + (table == "FieldValues" ? " ORDER BY RecordId,FieldId" : " ORDER BY Id");
            using var reader = command.ExecuteReader(); while (reader.Read()) rows.Add(table + ":" + JsonSerializer.Serialize(Enumerable.Range(0, reader.FieldCount).Select(reader.GetValue).ToArray()));
        }
        return string.Join('\n', rows);
    });
    public static void MigrateFile(string path, bool removeApprovedTriggers)
    {
        string settingsPath = Path.Combine(Path.GetTempPath(), "DynaMateMigration-" + Guid.NewGuid().ToString("N") + ".json");
        var db = new DatabaseManager(new DatabaseSettings(settingsPath));
        if (!Path.GetFileName(path).Equals("TestDiary.db", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("TestDiary.db 파일을 지정해 주세요.");
        try
        {
            db.ChangeFolder(Path.GetDirectoryName(Path.GetFullPath(path))!, DatabaseChangeMode.UseExisting, _ => false, _ => false);
            string before = Dump(db); Console.WriteLine("BACKUP: " + ValidationSchema.Install(db, removeApprovedTriggers));
            if (Dump(db) != before) throw new InvalidDataException("Existing data changed during migration");
            Console.WriteLine("PASS: validation schema installed; existing data and history preserved; user settings unchanged.");
        }
        finally { if (File.Exists(settingsPath)) File.Delete(settingsPath); }
    }
    public static void CheckRestart(string settingsPath)
    {
        var db = new DatabaseManager(new DatabaseSettings(settingsPath)); db.Initialize(_ => false, _ => false);
        var fields = new DiaryRepository(db).LoadDefinitions();
        Assert(fields[0].Rule.InputMode == FieldInputMode.Choice && fields[0].Rule.AllowedValues.SequenceEqual(new[] { "20T", "40T" }), "Restart allowed values");
        Assert(fields[1].Rule.NumberMax == 10 && fields[2].Rule.DateMax == "2026-12-31" && fields[3].Rule.TextPattern == "[A-Z]{2}-[0-9]{2}", "Restart all bounds and pattern");
        Console.WriteLine("PASS: validation rules and ordered choices restored in a separate process.");
    }
    public static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "DynamoValidationChecks-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            var settings = new DatabaseSettings(Path.Combine(root, "settings.json")); var db = new DatabaseManager(settings);
            db.ChangeFolder(Path.Combine(root, "data"), DatabaseChangeMode.CreateEmpty, _ => true, _ => true);
            var repo = new DiaryRepository(db); var writer = new DiaryViewModel(repo); writer.Reload();
            writer.SaveFields([
                new(-1, "장비", FieldKind.Text, 0, true, true, "20T"), new(-2, "설정값", FieldKind.Number, 1, true, true, "5"),
                new(-3, "일자", FieldKind.Date, 2, true, true, "2026-10-23"), new(-4, "코드", FieldKind.Text, 3, true, true, "AB-01"),
                new(-5, "확인", FieldKind.Checkbox, 4, true, true, "false")]);
            writer.Paste("20T\t1\t2026-10-01\tAB-01\tfalse\r\n40T\t2\t2026-10-02\tAB-02\ttrue\r\n60T\t100\t2027-01-01\ttoo-long-invalid\tfalse", [], 0, true); writer.Save();
            var originalFields = writer.Fields;
            settings.SetAllowQueryEditing(true);
            var initial = repo.Query(originalFields[2].Id, new(2026, 1, 1), new(2027, 12, 31));
            initial.Table.Rows[0][originalFields[3].ColumnName] = "AB-03"; repo.SaveQueryChanges(initial, settings);
            string originalData = Dump(db);
            var choice = new FieldRule(FieldInputMode.Choice, AllowedValuesJson: JsonSerializer.Serialize(new[] { "20T", "40T" }));
            var proposed = writer.Fields.Select((field, index) => field with { Rule = index switch {
                0 => choice, 1 => new(NumberMin: 0, NumberMax: 10), 2 => new(DateMin: "2026-01-01", DateMax: "2026-12-31"),
                3 => new(TextMaxLength: 8, TextPattern: "[A-Z]{2}-[0-9]{2}"), _ => FieldRule.None } }).ToList();
            Fails(() => repo.SaveFields(proposed, initial.Revision), "Old schema refuses rule writes without migration");
            Assert(Dump(db) == originalData && Convert.ToInt64(Sql(db, "SELECT Version FROM DiarySchemaState")) == 1, "Refusal preserves old data and version");
            string backup = ValidationSchema.Install(db); Assert(File.Exists(backup), "Migration creates safe backup");
            Assert(Dump(db) == originalData && Convert.ToInt64(Sql(db, "SELECT Version FROM DiarySchemaState")) == 2, "Migration preserves records, values and history");
            Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM sqlite_master WHERE type='trigger'")) == 0, "Validation migration uses no triggers");
            ValidationSchema.Install(db); Assert(Dump(db) == originalData, "Migration is idempotent");
            writer.Reload(); proposed = writer.Fields.Select((f, i) => f with { Rule = proposed[i].Rule }).ToList();
            Assert(writer.PreviewRuleConflicts(proposed).Count >= 4, "Existing conflicts reported before applying rules");
            Fails(() => writer.SaveFields(proposed), "Conflicting rule requires acknowledgement");
            writer.SaveFields(proposed, allowRuleConflicts: true);
            Assert(Dump(db) == originalData, "Rule application never rewrites existing values or history");
            var fields = writer.Fields; var equipment = fields[0]; var number = fields[1]; var date = fields[2]; var code = fields[3];
            Assert(equipment.Rule.AllowedValues.SequenceEqual(new[] { "20T", "40T" }) && number.Rule.NumberMax == 10, "Rules and allowed-value order restored");
            var restarted = new DiaryViewModel(new DiaryRepository(db)); restarted.Reload();
            Assert(restarted.Fields.SequenceEqual(fields), "Rule metadata survives new repository/viewmodel");
            var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardOutput = true, RedirectStandardError = true };
            info.ArgumentList.Add("--validation-restart-check"); info.ArgumentList.Add(settings.FilePath);
            using (var process = Process.Start(info)!)
            {
                if (!process.WaitForExit(15000)) { process.Kill(true); throw new TimeoutException("Validation restart timed out"); }
                Assert(process.ExitCode == 0, process.StandardError.ReadToEnd()); Console.Write(process.StandardOutput.ReadToEnd());
            }
            Assert(FieldValidation.Normalize(equipment, "40T") == "40T", "Allowed selection accepted");
            Fails(() => FieldValidation.Normalize(equipment, "60T"), "Unknown choice rejected");
            Fails(() => FieldValidation.Normalize(number, 11), "Number above maximum rejected");
            Fails(() => FieldValidation.Normalize(number, -1), "Number below minimum rejected");
            Fails(() => FieldValidation.Normalize(date, "2027-01-01"), "Date above maximum rejected");
            Fails(() => FieldValidation.Normalize(date, "2025-12-31"), "Date below minimum rejected");
            Fails(() => FieldValidation.Normalize(code, "AB-123456"), "Text length rejected");
            Fails(() => FieldValidation.Normalize(code, "ab-01"), "Text pattern rejected");
            Fails(() => FieldValidation.Normalize(equipment, ""), "Required value rejected");
            Fails(() => FieldValidation.ValidateRule(equipment with { Rule = choice with { AllowedValuesJson = "[\"20T\",\"20t\"]" } }), "Duplicate allowed values rejected");
            Fails(() => FieldValidation.ValidateRule(number with { Rule = new(NumberMin: 20, NumberMax: 10) }), "Reversed numeric bounds rejected");
            Fails(() => FieldValidation.ValidateRule(code with { Rule = new(TextPattern: "[") }), "Invalid regex rejected");
            string priorPaste = writer.CopyRows(writer.Table.Rows.Cast<DataRow>()); int rowCount = writer.Table.Rows.Count;
            Fails(() => writer.Paste("20T\t5\t2026-10-23\tAB-01\ttrue\r\n60T\t5\t2026-10-23\tAB-01\ttrue", [], 0, true), "Mixed Excel paste is rejected atomically");
            Assert(writer.Table.Rows.Count == rowCount && writer.CopyRows(writer.Table.Rows.Cast<DataRow>()) == priorPaste, "Rejected paste leaves complete working set unchanged");
            Fails(() => writer.Paste(writer.CopyRows([writer.Table.Rows[2]]), [], 0, true), "Cloning an invalid legacy row is blocked");
            writer.AddRow(); writer.Save();
            Assert(writer.Table.Rows.Count == 4, "Valid new row saves without rewriting unchanged legacy violations");
            writer.Table.Rows[0][number.ColumnName] = "99"; string beforeFailedSave = Dump(db);
            Fails(writer.Save, "Invalid direct authoring value blocks save"); Assert(Dump(db) == beforeFailedSave, "Failed validation changes neither data nor history"); writer.Reload();
            writer.Table.Rows[0][number.ColumnName] = "9.5";
            Sql(db, $"UPDATE FieldValidationRules SET NumberMax=9 WHERE FieldId={number.Id}");
            Fails(writer.Save, "Stale authoring metadata cannot bypass externally changed rule");
            Sql(db, $"UPDATE FieldValidationRules SET NumberMax=10 WHERE FieldId={number.Id}"); writer.Reload();
            var query = repo.Query(date.Id, new(2026, 1, 1), new(2027, 12, 31));
            query.Table.Rows[0][number.ColumnName] = "11"; Fails(() => repo.SaveQueryChanges(query, settings), "Lookup edit shares numeric validator");
            query.Table.RejectChanges(); query.Table.Rows[0][number.ColumnName] = "7.5";
            long history = Convert.ToInt64(Sql(db, "SELECT count(*) FROM RecordChangeHistory"));
            Assert(repo.SaveQueryChanges(query, settings) == 1 && Convert.ToInt64(Sql(db, "SELECT count(*) FROM RecordChangeHistory")) == history + 1, "Valid lookup edit saves data and exactly one history entry");
            query = repo.Query(date.Id, new(2026, 1, 1), new(2027, 12, 31)); query.Table.Rows[0][number.ColumnName] = "7.500";
            Assert(repo.SaveQueryChanges(query, settings) == 0 && Convert.ToInt64(Sql(db, "SELECT count(*) FROM RecordChangeHistory")) == history + 1, "Equivalent numeric value creates no update or history");
            Sql(db, "CREATE UNIQUE INDEX FailValidationHistory ON RecordChangeHistory(NewValue) WHERE NewValue='8.5'");
            query = repo.Query(date.Id, new(2026, 1, 1), new(2027, 12, 31)); query.Table.Rows[0][number.ColumnName] = "8.5"; query.Table.Rows[1][number.ColumnName] = "8.5";
            string beforeFailure = Dump(db); Fails(() => repo.SaveQueryChanges(query, settings), "Storage failure interrupts a multi-row save");
            Assert(Dump(db) == beforeFailure && query.ChangedRowCount == 2, "Storage failure rolls back values and history while preserving draft"); Sql(db, "DROP INDEX FailValidationHistory");
            Sql(db, $"UPDATE FieldValues SET Value='60T' WHERE RecordId=1 AND FieldId={equipment.Id}; UPDATE FieldValues SET Value='bad' WHERE RecordId=1 AND FieldId={fields[4].Id};");
            long externalHistory = Convert.ToInt64(Sql(db, "SELECT count(*) FROM RecordChangeHistory"));
            query = repo.Query(date.Id, new(2026, 1, 1), new(2027, 12, 31));
            Assert(FieldValidation.Error(equipment, query.Table.Rows[0][equipment.ColumnName]) is not null && FieldValidation.Error(fields[4], query.Table.Rows[0][fields[4].ColumnName]) is not null, "Invalid DB Browser values load with warning and remain raw");
            Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM RecordChangeHistory")) == externalHistory, "External edits and reads create no history");
            UiChecks(db, settings, equipment, number, date, code);
            Assert(Convert.ToInt64(Sql(db, "SELECT count(*) FROM sqlite_master WHERE type='trigger'")) == 0, "UI and repository never create validation triggers");
            Console.WriteLine($"PASS: {count} validation checks (migration, rules, list/ranges/format/required, paste, UI warnings, history and rollback).");
        }
        finally { if (Path.GetDirectoryName(root) == Path.TrimEndingDirectorySeparator(Path.GetTempPath()) && Path.GetFileName(root).StartsWith("DynamoValidationChecks-")) Directory.Delete(root, true); }
    }
    static void UiChecks(DatabaseManager db, DatabaseSettings settings, FieldDefinition equipment, FieldDefinition number, FieldDefinition date, FieldDefinition code)
    {
        using var author = new DiaryView(); author.AttachDatabase(db);
        var window = new Window { Content = author, Width = 1000, Height = 700, ShowInTaskbar = false };
        try
        {
            window.Show(); EntryUiWait.Wait(author.LoadingTask); window.UpdateLayout(); var grid = (DataGrid)author.FindName("DiaryGrid");
            var item = grid.Items.OfType<DataRowView>().First(row => (long)row["_id"] == 1);
            var equipmentColumn = grid.Columns.Single(c => c.SortMemberPath == equipment.ColumnName);
            var content = equipmentColumn.GetCellContent(item); var cell = Parent<DataGridCell>(content)!;
            Assert(cell.ToolTip is string tooltip && tooltip.Contains("지정 목록") && cell.Background is SolidColorBrush brush && brush.Color == UiTheme.Brush("DangerSurfaceBrush").Color, "Existing violation gets warning background and tooltip");
            grid.CurrentCell = new DataGridCellInfo(item, equipmentColumn); grid.Focus(); Assert(grid.BeginEdit(), "Begin choice edit"); window.UpdateLayout();
            var combo = Children<ComboBox>(equipmentColumn.GetCellContent(item)).First();
            Assert(!combo.IsEditable && combo.Items.Count == 2, "Choice editor disallows arbitrary text");
            combo.SelectedItem = "20T"; grid.CommitEdit(DataGridEditingUnit.Cell, true); grid.CommitEdit(DataGridEditingUnit.Row, true);
            Assert(item[equipment.ColumnName].ToString() == "20T", "Choice selection updates row");
            var numberColumn = grid.Columns.Single(c => c.SortMemberPath == number.ColumnName); grid.CurrentCell = new DataGridCellInfo(item, numberColumn); grid.BeginEdit(); window.UpdateLayout();
            var numberEditor = (TextBox)numberColumn.GetCellContent(item); numberEditor.Text = "11";
            Assert(!grid.CommitEdit(DataGridEditingUnit.Cell, true), "Authoring editor rejects out-of-range value");
            grid.CancelEdit(DataGridEditingUnit.Cell); grid.CancelEdit(DataGridEditingUnit.Row);
            var dateColumn = grid.Columns.Single(c => c.SortMemberPath == date.ColumnName); grid.CurrentCell = new DataGridCellInfo(item, dateColumn);
            Assert(grid.BeginEdit(), "Begin date edit"); window.UpdateLayout();
            Assert(Children<DatePicker>(dateColumn.GetCellContent(item)).Any(), "Date field uses DatePicker editor");
            grid.CancelEdit(DataGridEditingUnit.Cell); grid.CancelEdit(DataGridEditingUnit.Row);
        }
        finally { window.Close(); }
        using var lookup = new DiaryQueryView(); lookup.AttachDatabase(db, settings);
        var queryWindow = new Window { Content = lookup, Width = 1000, Height = 700, ShowInTaskbar = false };
        try
        {
            queryWindow.Show(); lookup.ExecuteQuery(date.Id, new(2026, 1, 1), new(2027, 12, 31)); queryWindow.UpdateLayout(); EntryUiWait.Pump();
            var grid = (DataGrid)lookup.FindName("QueryGrid"); var column = grid.Columns.Single(c => c.SortMemberPath == equipment.ColumnName);
            Assert(column is DataGridTemplateColumn, "Lookup uses same choice column factory");
            var first = grid.Items.OfType<DataRowView>().First(row => (long)row["_id"] == 1);
            Assert(Parent<DataGridCell>(column.GetCellContent(first))!.ToolTip is string, "Lookup displays same external-value warning");
            var numeric = grid.Columns.Single(c => c.SortMemberPath == number.ColumnName); grid.CurrentCell = new DataGridCellInfo(first, numeric); grid.Focus(); grid.BeginEdit(); queryWindow.UpdateLayout();
            var editor = (TextBox)numeric.GetCellContent(first); editor.Text = "-1";
            Assert(!grid.CommitEdit(DataGridEditingUnit.Cell, true), "Lookup editor shares range restrictions");
            grid.CancelEdit(DataGridEditingUnit.Cell); grid.CancelEdit(DataGridEditingUnit.Row);
        }
        finally { queryWindow.Close(); }
        var ruleEditor = new FieldRuleEditor(); ruleEditor.SetKind(FieldKind.Text); ruleEditor.LoadRule(equipment.Rule);
        var editorWindow = new Window { Content = ruleEditor, Width = 700, Height = 650, ShowInTaskbar = false };
        try
        {
            editorWindow.Show(); editorWindow.UpdateLayout();
            var allowedInput = (TextBox)typeof(FieldRuleEditor).GetField("allowedText", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(ruleEditor)!;
            var list = (ListBox)typeof(FieldRuleEditor).GetField("list", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(ruleEditor)!;
            void Click(string text) => Children<Button>(ruleEditor).First(b => Equals(b.Content, text)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            allowedInput.Text = "60T"; Click("추가"); Assert(ruleEditor.BuildRule().AllowedValues.Count == 3, "Allowed-value UI adds entries");
            allowedInput.Text = "60t"; Click("추가"); Assert(ruleEditor.BuildRule().AllowedValues.Count == 3, "Allowed-value UI rejects duplicates");
            list.SelectedIndex = 2; allowedInput.Text = "80T"; Click("수정"); Click("위로");
            Assert(ruleEditor.BuildRule().AllowedValues.SequenceEqual(new[] { "20T", "80T", "40T" }), "Allowed-value UI edits and reorders");
            Click("삭제"); Assert(ruleEditor.BuildRule().AllowedValues.SequenceEqual(new[] { "20T", "40T" }), "Allowed-value UI deletes metadata entries");
        }
        finally { editorWindow.Close(); }
    }
    static T? Parent<T>(DependencyObject? item) where T : DependencyObject { while (item is not null) { if (item is T found) return found; item = VisualTreeHelper.GetParent(item); } return null; }
    static IEnumerable<T> Children<T>(DependencyObject parent) where T : DependencyObject
    { if (parent is T match) yield return match; for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++) foreach (var child in Children<T>(VisualTreeHelper.GetChild(parent, i))) yield return child; }
}
