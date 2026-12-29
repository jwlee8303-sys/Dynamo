using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Dynamo;

static class FieldManagerChecks
{
    static int count;
    static void Assert(bool value, string reason) { count++; if (!value) throw new Exception(reason); }
    static T Get<T>(object owner, string name) => (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
    static IEnumerable<Button> Buttons(DependencyObject root)
    {
        if (root is Button button) yield return button;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in Buttons(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
    static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    static void Click(Window window, string title) => Click(Buttons(window).First(b => b.Content as string == title));
    static string Dump(DatabaseManager db, long maxFieldId = long.MaxValue) => db.Execute(connection =>
    {
        var result = new List<string>();
        foreach (string table in new[] { "DiaryRecords", "FieldValues", "RecordChangeHistory" })
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT * FROM " + table + (table == "FieldValues" ? " WHERE FieldId <= $max ORDER BY RecordId,FieldId" : " ORDER BY Id");
            command.Parameters.AddWithValue("$max", maxFieldId);
            using var reader = command.ExecuteReader();
            while (reader.Read()) result.Add(table + JsonSerializer.Serialize(Enumerable.Range(0, reader.FieldCount).Select(reader.GetValue).ToArray()));
        }
        return string.Join('\n', result);
    });
    public static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "DynamoFieldManager-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var db = new DatabaseManager(new DatabaseSettings(Path.Combine(root, "settings.json")));
            db.ChangeFolder(Path.Combine(root, "data"), DatabaseChangeMode.CreateEmpty, _ => true, _ => true);
            var repo = new DiaryRepository(db); var model = new DiaryViewModel(repo); model.Reload();
            ValidationSchema.Install(db); model.Reload();
            var choice = new FieldRule(FieldInputMode.Choice, AllowedValuesJson: "[\"20T\",\"40T\"]");
            model.SaveFields([new(-1, "장비", FieldKind.Text, 0, true, true, "20T") { Rule = choice },
                new(-2, "값", FieldKind.Number, 1, true, false, "2") { Rule = new(NumberMin: 0, NumberMax: 10) },
                new(-3, "일자", FieldKind.Date, 2, true, false, "2026-10-23")]);
            model.AddRow(); model.Save();
            string dataBefore = Dump(db); var original = model.Fields.ToArray();
            int prompts = 0; bool discard = false;
            var window = new FieldManagerWindow(model) { DiscardConfirmation = _ => { prompts++; return discard; } };
            window.Show(); window.UpdateLayout(); EntryUiWait.Pump();
            var list = Get<ListBox>(window, "list"); var name = Get<TextBox>(window, "name");
            var rules = Get<FieldRuleEditor>(window, "rules"); var apply = Get<Button>(window, "applyButton");
            var fields = Get<ObservableCollection<FieldDefinition>>(window, "fields");
            Assert(list.SelectedIndex == -1 && (string)apply.Content == "항목 추가", "Initial new mode");
            Assert(Buttons(window).Count(b => b.Content as string is "항목 추가" or "항목 수정") == 1, "Single add/edit button");
            list.SelectedIndex = 0; EntryUiWait.Pump();
            Assert(prompts == 0 && (string)apply.Content == "항목 수정", "Clean selection enters edit without prompting");
            Assert(name.Text == "장비" && rules.BuildRule() == choice && Get<CheckBox>(window, "required").IsChecked == true, "Selection loads complete definition");
            Assert(!Get<ComboBox>(window, "type").IsEnabled, "Persisted type protected");
            name.Text = "변경중"; list.SelectedIndex = 1;
            Assert(prompts == 1 && list.SelectedIndex == 0 && name.Text == "변경중", "Cancelled selection preserves draft and selected ID");
            Click(window, "신규 항목");
            Assert(prompts == 2 && list.SelectedIndex == 0 && name.Text == "변경중", "Cancelled reset preserves draft");
            discard = true; list.SelectedIndex = 1;
            Assert(prompts == 3 && rules.BuildRule().NumberMax == 10 && name.Text == "값", "Confirmed selection loads numeric rules");
            Get<TextBox>(rules, "min").Text = "invalid";
            discard = false; Click(window, "신규 항목");
            Assert(prompts == 4 && Get<TextBox>(rules, "min").Text == "invalid", "Invalid raw rule is protected");
            discard = true; Click(window, "신규 항목");
            Assert(list.SelectedIndex == -1 && name.Text == "" && Get<TextBox>(window, "defaultValue").Text == "" && Get<ComboBox>(window, "type").SelectedIndex == 0, "New clears identity, name, default, type");
            Assert(Get<ComboBox>(window, "type").IsEnabled && Get<CheckBox>(window, "required").IsChecked == false && Get<CheckBox>(window, "active").IsChecked == true, "New resets flags and enables type");
            Assert(rules.BuildRule().AllowedValues.Count == 0 && rules.BuildRule().NumberMin is null && rules.BuildRule().InputMode == FieldInputMode.Free, "New clears limits and allowed values");
            Get<TextBox>(rules, "allowedText").Text = "pending"; discard = false;
            list.SelectedIndex = 0;
            Assert(list.SelectedIndex == -1 && Get<TextBox>(rules, "allowedText").Text == "pending", "Pending allowed value protected on selection");
            discard = true; Click(window, "신규 항목"); name.Text = "새 초안";
            rules.LoadRule(choice); Get<TextBox>(window, "defaultValue").Text = "40T";
            Click(apply);
            long newId = ((FieldDefinition)list.SelectedItem).Id;
            Assert(fields.Count == 4 && newId < 0 && (string)apply.Content == "항목 수정", "Add stages one field and enters edit");
            name.Text = "새 항목"; Click(apply);
            Assert(fields.Count == 4 && ((FieldDefinition)list.SelectedItem).Id == newId, "Repeated button edits same staged ID");
            Assert(repo.LoadDefinitions().Count == 3, "Apply does not write database");
            list.SelectedIndex = 0; name.Text = "장비명"; Click(apply);
            Assert(fields[0].Id == original[0].Id && fields[0].Rule == choice, "Edit preserves persisted ID and allowed values");
            name.Text = "미적용"; Click(window, "전체 저장");
            Assert(window.IsVisible && Get<TextBlock>(window, "status").Text.Contains("먼저") && repo.LoadDefinitions()[0].Name == "장비", "Whole save blocks unapplied draft");
            Click(window, "아래로");
            Assert(name.Text == "미적용" && ((FieldDefinition)list.SelectedItem).Id == original[0].Id, "Reordering preserves draft and selection");
            discard = false; window.Close();
            Assert(window.IsVisible, "Closing protects unsaved changes");
            discard = true; window.Close();
            Assert(repo.LoadDefinitions().Count == 3 && Dump(db) == dataBefore, "Discard preserves database and records");

            var saveWindow = new FieldManagerWindow(model) { DiscardConfirmation = _ => true };
            Exception? callbackError = null;
            saveWindow.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                try
                {
                    var saveList = Get<ListBox>(saveWindow, "list"); saveList.SelectedIndex = 0;
                    Get<TextBox>(saveWindow, "name").Text = "장비명"; Click(Get<Button>(saveWindow, "applyButton"));
                    Click(saveWindow, "신규 항목"); Get<TextBox>(saveWindow, "name").Text = "새 항목";
                    Get<FieldRuleEditor>(saveWindow, "rules").LoadRule(choice);
                    Get<TextBox>(saveWindow, "defaultValue").Text = "40T";
                    Click(Get<Button>(saveWindow, "applyButton")); Click(saveWindow, "전체 저장");
                    if (saveWindow.IsVisible) throw new Exception(Get<TextBlock>(saveWindow, "status").Text);
                }
                catch (Exception error) { callbackError = error; saveWindow.Close(); }
            }));
            bool? result = saveWindow.ShowDialog(); if (callbackError is not null) throw callbackError;
            Assert(result == true, "Whole save completes dialog");
            var restarted = new DiaryViewModel(new DiaryRepository(db)); restarted.Reload();
            Assert(restarted.Fields.Count == 4 && restarted.Fields[0].Id == original[0].Id && restarted.Fields[0].Name == "장비명", "Save and reload preserve original ID");
            Assert(restarted.Fields[0].Rule == choice && restarted.Fields[3].Rule == choice && restarted.Fields[3].Id > 0 && restarted.Fields[3].DefaultValue == "40T", "New ID and rule settings persist");
            Assert(Dump(db, original.Max(f => f.Id)) == dataBefore, "Field manager save preserves records, original values and history");
            Console.WriteLine($"PASS: {count} field manager mode, draft protection, staged apply and persistence assertions.");
        }
        finally { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); Directory.Delete(root, true); }
    }
}
