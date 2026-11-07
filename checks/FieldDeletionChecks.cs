using System.Collections.ObjectModel;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Dynamo;
using Microsoft.Data.Sqlite;

static class FieldDeletionChecks
{
    static int count;
    static void Assert(bool condition,string reason){count++;if(!condition)throw new Exception(reason);}
    static void Fails(Action action,string reason){try{action();}catch(Exception){count++;return;}throw new Exception(reason);}
    static object? Sql(DatabaseManager db,string sql)=>db.Execute(c=>{using var cmd=c.CreateCommand();cmd.CommandText=sql;return cmd.ExecuteScalar();});
    static T Get<T>(object owner,string name)=>(T)owner.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(owner)!;
    static void Click(Button button)=>button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    static string Dump(SqliteConnection c)
    {
        var rows=new List<string>();var tables=new List<string>();
        using(var cmd=c.CreateCommand()) {cmd.CommandText="SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name";using var r=cmd.ExecuteReader();while(r.Read())tables.Add(r.GetString(0));}
        foreach(string table in tables)
        {
            using var cmd=c.CreateCommand();cmd.CommandText="SELECT * FROM \""+table.Replace("\"","\"\"")+"\" ORDER BY rowid";
            using var reader=cmd.ExecuteReader();while(reader.Read())rows.Add(table+JsonSerializer.Serialize(Enumerable.Range(0,reader.FieldCount).Select(reader.GetValue).ToArray()));
        }
        return string.Join('\n',rows);
    }
    static string Dump(DatabaseManager db)=>db.Execute(Dump);
    static SqliteConnection Open(string path,SqliteOpenMode mode=SqliteOpenMode.ReadOnly)
    {var c=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=path,Mode=mode,Pooling=false,ForeignKeys=true}.ToString());c.Open();return c;}
    public static void Inspect(string path)
    {
        using var c=Open(path);using var cmd=c.CreateCommand();cmd.CommandText="SELECT name,sql FROM sqlite_master WHERE type IN ('table','trigger') AND name NOT LIKE 'sqlite_%' ORDER BY name";
        using var r=cmd.ExecuteReader();while(r.Read())Console.WriteLine(r.GetString(0)+": "+r.GetString(1));
    }
    public static void Restart(string settingsPath,long deletedId,long survivorId)
    {
        var db=new DatabaseManager(new DatabaseSettings(settingsPath));db.Initialize(_=>false,_=>false);var fields=new DiaryRepository(db).LoadDefinitions();
        Assert(!fields.Any(f=>f.Id==deletedId)&&fields.Any(f=>f.Id==survivorId),"Restart does not resurrect deleted fields");
        Assert(Convert.ToInt64(Sql(db,"SELECT count(*) FROM RecordChangeHistory"))==1&&Convert.ToInt64(Sql(db,"SELECT count(*) FROM DeletedFieldDefinitions"))==1,"Restart retains history and deleted name archive");
        Console.WriteLine("PASS: deleted field stays deleted and history survives in a separate process.");
    }
    static (DatabaseManager Db,DatabaseSettings Settings,DiaryRepository Repo,List<FieldDefinition> Fields) Fixture(string root)
    {
        var settings=new DatabaseSettings(Path.Combine(root,"settings.json"));var db=new DatabaseManager(settings);
        db.ChangeFolder(Path.Combine(root,"data"),DatabaseChangeMode.CreateEmpty,_=>true,_=>true);
        var repo=new DiaryRepository(db);var writer=new DiaryViewModel(repo);writer.Reload();ValidationSchema.Install(db);writer.Reload();
        writer.SaveFields([new(-1,"일자",FieldKind.Date,0,true,false,"2026-01-01"),new(-2,"PID_Set(P)",FieldKind.Text,1,true,false,"20T"){Rule=new(FieldInputMode.Choice,AllowedValuesJson:"[\"20T\",\"40T\"]")},
            new(-3,"PID_Set(I)",FieldKind.Number,2,true,false,"2"),new(-4,"빈 항목",FieldKind.Text,3,true,false,"")]);
        writer.Paste("2026-01-01\t20T\t1\t\r\n2026-01-02\t40T\t2\t",[],0,true);writer.Save();
        var fields=writer.Fields;settings.SetAllowQueryEditing(true);var result=repo.Query(fields[0].Id,new(2026,1,1),new(2026,1,31));result.Table.Rows[0][fields[1].ColumnName]="40T";repo.SaveQueryChanges(result,settings);
        settings.SetAllowQueryEditing(false);return(db,settings,repo,fields);
    }
    public static void Run()
    {
        string root=Path.Combine(Path.GetTempPath(),"DynamoFieldDeletion-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var (db,settings,repo,fields)=Fixture(root);long target=fields[1].Id,empty=fields[3].Id;
            var plan=repo.InspectFieldDeletion(target);
            Assert(plan.IsEav&&plan.StorageColumn=="Value"&&plan.Name=="PID_Set(P)"&&plan.RecordsWithValues==2&&plan.HistoryCount==1,"Preview resolves EAV field by ID with count/history");
            Assert(plan.Warning.Contains("FieldValues.Value")&&plan.Warning.Contains("영구 삭제")&&plan.Warning.Contains("2건"),"Confirmation includes real storage, count and warning");
            string before=Dump(db);string settingsBefore=File.ReadAllText(settings.FilePath);
            Assert(repo.DeleteField(plan,_=>false) is null&&Dump(db)==before,"Cancelled deletion changes no DB data");
            Assert(!Directory.Exists(Path.Combine(root,"data","Backups")),"Cancellation creates no deletion backup");
            Fails(()=>repo.InspectFieldDeletion(0),"System ID blocked");Fails(()=>repo.InspectFieldDeletion(-1),"Negative system/draft ID cannot touch DB");Fails(()=>repo.InspectFieldDeletion(99999),"Unknown field blocked");
            string blocked=Path.Combine(root,"not-a-directory");File.WriteAllText(blocked,"blocked");
            Fails(()=>repo.DeleteField(plan,_=>true,blocked),"Backup path failure aborts");Assert(Dump(db)==before,"Backup failure rolls back without deleting values/metadata");
            Sql(db,$"UPDATE FieldValues SET Value='20T' WHERE FieldId={target} AND RecordId=1");
            Fails(()=>repo.DeleteField(plan,_=>true),"Direct edit after confirmation invalidates plan");
            Assert(Convert.ToInt64(Sql(db,$"SELECT count(*) FROM FieldDefinitions WHERE Id={target}"))==1,"Stale plan preserves field");
            Sql(db,$"UPDATE FieldValues SET Value='40T' WHERE FieldId={target} AND RecordId=1");
            plan=repo.InspectFieldDeletion(target);before=Dump(db);
            string otherValues=db.Execute(c=>{using var cmd=c.CreateCommand();cmd.CommandText=$"SELECT group_concat(RecordId||':'||FieldId||':'||Value,'|') FROM (SELECT * FROM FieldValues WHERE FieldId<>{target} ORDER BY RecordId,FieldId)";return (string)cmd.ExecuteScalar()!;});
            var result=repo.DeleteField(plan,_=>true)!;
            Assert(File.Exists(result.BackupPath)&&Path.GetDirectoryName(result.BackupPath)==Path.Combine(root,"data","Backups"),"Verified backup is next to active DB in Backups");
            using(var backup=Open(result.BackupPath))Assert(Dump(backup)==before,"Backup contains complete immediately preceding database");
            Assert(!repo.LoadDefinitions().Any(f=>f.Id==target),"Definition permanently removed");
            Assert(Convert.ToInt64(Sql(db,$"SELECT count(*) FROM FieldValues WHERE FieldId={target}"))==0,"Target values removed");
            Assert(Convert.ToInt64(Sql(db,$"SELECT count(*) FROM FieldValidationRules WHERE FieldId={target}"))==0&&Convert.ToInt64(Sql(db,$"SELECT count(*) FROM FieldAllowedValues WHERE FieldId={target}"))==0,"Rules and choices removed consistently");
            Assert(Convert.ToInt64(Sql(db,"SELECT count(*) FROM DiaryRecords"))==2,"Other record rows preserved");
            Assert((string)Sql(db,$"SELECT group_concat(RecordId||':'||FieldId||':'||Value,'|') FROM (SELECT * FROM FieldValues WHERE FieldId<>{target} ORDER BY RecordId,FieldId)")! ==otherValues,"Other field values preserved exactly");
            Assert(Convert.ToInt64(Sql(db,"SELECT count(*) FROM RecordChangeHistory"))==1&&(string)Sql(db,"SELECT OldValue||'>'||NewValue FROM RecordChangeHistory")! =="20T>40T","Existing history values preserved");
            Assert((string)Sql(db,$"SELECT Name FROM DeletedFieldDefinitions WHERE FieldId={target}")! =="PID_Set(P)","Deleted field name preserved by original ID");
            Assert(File.ReadAllText(settings.FilePath)==settingsBefore,"Repository deletion leaves user settings intact");
            Assert(Convert.ToInt64(Sql(db,"SELECT count(*) FROM sqlite_master WHERE type='trigger'"))==0,"No triggers introduced");
            var emptyPlan=repo.InspectFieldDeletion(empty);Assert(emptyPlan.RecordsWithValues==0,"Empty values counted as no populated records");
            repo.DeleteField(emptyPlan,_=>true);Assert(!repo.LoadDefinitions().Any(f=>f.Id==empty),"Empty field permanently deleted");
            var start=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false,CreateNoWindow=true,WindowStyle=ProcessWindowStyle.Hidden,RedirectStandardOutput=true,RedirectStandardError=true};
            foreach(string arg in new[]{"--field-deletion-restart",settings.FilePath,target.ToString(),fields[2].Id.ToString()})start.ArgumentList.Add(arg);
            using(var child=Process.Start(start)!){if(!child.WaitForExit(15000)){child.Kill(true);throw new TimeoutException("Field deletion restart timed out");}Assert(child.ExitCode==0,child.StandardError.ReadToEnd());Console.Write(child.StandardOutput.ReadToEnd());}
            StructuralChecks(Path.Combine(root,"structures"));PhysicalChecks(Path.Combine(root,"physical"));WalCheck(Path.Combine(root,"wal"));// 실제 앱처럼 await 이후 코드가 UI 스레드로 돌아오도록 동기화 컨텍스트를 설치한다.
            var previousContext=SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(System.Windows.Threading.Dispatcher.CurrentDispatcher));
            try{UiChecks(Path.Combine(root,"ui"));}finally{SynchronizationContext.SetSynchronizationContext(previousContext);}
            Console.WriteLine($"PASS: {count} field-deletion checks (confirmation, verified backup/WAL, EAV/physical DROP, references, history, rollback, restart and UI synchronization).");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if(Path.GetDirectoryName(Path.GetFullPath(root))!=Path.TrimEndingDirectorySeparator(Path.GetTempPath()) || !Path.GetFileName(root).StartsWith("DynamoFieldDeletion-")) throw new InvalidOperationException("Unsafe test cleanup path");
            Directory.Delete(root,true);
        }
    }
    static void StructuralChecks(string root)
    {
        var (db,_,repo,fields)=Fixture(root);long id=fields[1].Id;
        Sql(db,"CREATE TABLE ProtectedHistory(Id INTEGER PRIMARY KEY,FieldId INTEGER REFERENCES FieldDefinitions(Id) ON DELETE CASCADE)");string before=Dump(db);
        Fails(()=>repo.InspectFieldDeletion(id),"Unknown/cascading history reference blocks deletion");Assert(Dump(db)==before,"Unsafe reference does not alter history/schema");
        Sql(db,"DROP TABLE ProtectedHistory; CREATE TRIGGER ExistingDefinitionTrigger AFTER DELETE ON FieldDefinitions BEGIN SELECT 1; END;");
        Fails(()=>repo.InspectFieldDeletion(id),"Existing affected trigger blocks deletion without removing it");
        Assert(Convert.ToInt64(Sql(db,"SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name='ExistingDefinitionTrigger'"))==1,"Existing trigger retained");
    }
    static void PhysicalChecks(string root)
    {
        var settings=new DatabaseSettings(Path.Combine(root,"settings.json"));var db=new DatabaseManager(settings);db.ChangeFolder(Path.Combine(root,"data"),DatabaseChangeMode.CreateEmpty,_=>true,_=>true);
        Sql(db,"""
            CREATE TABLE FieldDefinitions(Id INTEGER PRIMARY KEY AUTOINCREMENT,Name TEXT,ColumnName TEXT);
            CREATE TABLE TestRecords(Id INTEGER PRIMARY KEY, "PID_""quoted" REAL,Keep TEXT);
            INSERT INTO FieldDefinitions VALUES(1,'사용자 표시 이름','PID_"quoted'),(2,'시스템','Id');
            INSERT INTO TestRecords VALUES(10,3.5,'유지');
            CREATE TABLE DiarySchemaState(Id INTEGER PRIMARY KEY,Version INTEGER,Revision INTEGER);INSERT INTO DiarySchemaState VALUES(1,1,0);
            CREATE TABLE RecordChangeHistory(Id INTEGER PRIMARY KEY,RecordId INTEGER,FieldId INTEGER,OldValue TEXT,NewValue TEXT,ChangedUtc TEXT);
            INSERT INTO RecordChangeHistory VALUES(1,10,1,'2','3.5','test');
            """);
        var repo=new DiaryRepository(db);Fails(()=>repo.InspectFieldDeletion(2),"Physical primary key is protected");
        var plan=repo.InspectFieldDeletion(1);Assert(!plan.IsEav&&plan.RecordsWithValues==1&&plan.StorageColumn=="PID_\"quoted","Physical column mapped through explicit metadata");
        Sql(db,"CREATE INDEX BlockDrop ON TestRecords(\"PID_\"\"quoted\")");plan=repo.InspectFieldDeletion(1);string before=Dump(db);
        Fails(()=>repo.DeleteField(plan,_=>true),"Indexed physical column DROP fails and rolls back");Assert(Dump(db)==before&&Convert.ToInt64(Sql(db,"SELECT count(*) FROM sqlite_master WHERE name='DeletedFieldDefinitions'"))==0,"Failed DROP rolls back archive creation and keeps data/history");
        Sql(db,"DROP INDEX BlockDrop");plan=repo.InspectFieldDeletion(1);var result=repo.DeleteField(plan,_=>true)!;
        Assert(Convert.ToInt64(Sql(db,"SELECT count(*) FROM pragma_table_info('TestRecords') WHERE name='PID_'||char(34)||'quoted'"))==0,"Quoted real column dropped safely");
        Assert((string)Sql(db,"SELECT Keep FROM TestRecords WHERE Id=10")! =="유지"&&Convert.ToInt64(Sql(db,"SELECT count(*) FROM RecordChangeHistory"))==1,"Physical DROP preserves other columns, IDs and history");
        Assert(File.Exists(result.BackupPath),"Physical DROP has verified backup");
    }
    static void WalCheck(string root)
    {
        var (db,_,repo,fields)=Fixture(root);
        using var external=Open(db.CurrentPath!,SqliteOpenMode.ReadWrite);using var cmd=external.CreateCommand();cmd.CommandText="PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; UPDATE FieldValues SET Value='20T' WHERE FieldId="+fields[1].Id+" AND RecordId=1";cmd.ExecuteNonQuery();
        Assert(File.Exists(db.CurrentPath+"-wal"),"WAL test has live committed WAL pages");string before=Dump(db);
        var result=repo.DeleteField(repo.InspectFieldDeletion(fields[1].Id),_=>true)!;
        using(var backup=Open(result.BackupPath))Assert(Dump(backup)==before,"Online backup includes committed WAL values");
    }
    static void UiChecks(string root)
    {
        var (db,settings,repo,fields)=Fixture(root);using var entry=new DiaryView();using var query=new DiaryQueryView();
        var tabs=new TabControl();tabs.Items.Add(new TabItem{Header="작성",Content=entry});tabs.Items.Add(new TabItem{Header="조회",Content=query});var window=new Window{Content=tabs,Width=1200,Height=850};
        FieldManagerWindow? dialog=null;
        try
        {
            entry.AttachDatabase(db);query.AttachDatabase(db,settings);window.Show();EntryUiWait.Wait(entry.LoadingTask);EntryUiWait.Wait(query.QueryTask);
            query.ExecuteQuery(fields[0].Id,new(2026,1,1),new(2026,1,31));var grid=(DataGrid)query.FindName("QueryGrid");
            query.SetVisibleFields(new[]{0L,fields[0].Id,fields[2].Id});EntryUiWait.Pump();
            ((ComboBox)query.FindName("SearchField")).SelectedItem=query.Model!.SearchFields.Single(f=>f.Id==fields[1].Id);((TextBox)query.FindName("SearchValue")).Text="40T";
            query.SetColumnFilter(new(fields[1].Id,DiaryFilterOperator.Equal,"40T"));EntryUiWait.Wait(query.QueryTask);
            query.SetColumnFilter(new(fields[2].Id,DiaryFilterOperator.AtLeast,"1"));EntryUiWait.Wait(query.QueryTask);
            grid.Columns.Single(c=>c.SortMemberPath==fields[2].ColumnName).DisplayIndex=1;
            var remainingOrder=grid.Columns.OrderBy(c=>c.DisplayIndex).Where(c=>c.SortMemberPath!=fields[1].ColumnName).Select(c=>c.SortMemberPath).ToArray();
            typeof(DiaryQueryView).GetMethod("GridSorting",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(query,[grid,new DataGridSortingEventArgs(grid.Columns.Single(c=>c.SortMemberPath==fields[1].ColumnName))]);EntryUiWait.Wait(query.QueryTask);
            dialog=new FieldManagerWindow(entry.Model!){Owner=window,DiscardConfirmation=_=>true};dialog.Show();dialog.UpdateLayout();
            var list=Get<ListBox>(dialog,"list");var delete=Get<Button>(dialog,"deleteButton");
            Assert(!delete.IsEnabled,"Delete disabled with no selection");list.SelectedItem=Get<ObservableCollection<FieldDefinition>>(dialog,"fields").Single(f=>f.Id==fields[1].Id);
            Assert(delete.IsEnabled,"Selected user field enables delete");
            string warning="";dialog.DeletionConfirmation=text=>{warning=text;return false;};string before=Dump(db);Click(delete);EntryUiWait.Wait(dialog.DeletionTask);
            Assert(Dump(db)==before&&warning.Contains("PID_Set(P)")&&warning.Contains("FieldValues.Value"),"UI cancellation shows metadata and preserves DB");
            query.TrySetEditingAllowed(true);query.Model.Result!.Table.Rows[0][fields[2].ColumnName]="5";query.PendingChangesPrompt=(_,_)=>PendingChangesChoice.Cancel;
            dialog.DeletionConfirmation=_=>true;Click(delete);EntryUiWait.Wait(dialog.DeletionTask);Assert(repo.LoadDefinitions().Any(f=>f.Id==fields[1].Id)&&query.Model.IsDirty,"Pending lookup edit cancellation blocks field deletion");
            query.PendingChangesPrompt=(_,_)=>PendingChangesChoice.Discard;query.TrySetEditingAllowed(false);Click(delete);EntryUiWait.Wait(dialog.DeletionTask);EntryUiWait.Wait(query.QueryTask);EntryUiWait.Pump();
            Assert(!entry.Model!.Fields.Any(f=>f.Id==fields[1].Id)&&!((DataGrid)entry.FindName("DiaryGrid")).Columns.Any(c=>c.SortMemberPath==fields[1].ColumnName),"Authoring grid synchronized immediately");
            Assert(!query.Model.SearchFields.Any(f=>f.Id==fields[1].Id)&&!grid.Columns.Any(c=>c.SortMemberPath==fields[1].ColumnName),"Lookup/search columns synchronized");
            Assert(((ComboBox)query.FindName("SearchField")).SelectedItem is null&&Get<Dictionary<long,DiaryFilter>>(query,"columnFilters").Keys.SequenceEqual(new[]{fields[2].Id}),"Only deleted primary search/filter cleared");
            Assert(grid.Columns.OrderBy(c=>c.DisplayIndex).Select(c=>c.SortMemberPath).SequenceEqual(remainingOrder),"Remaining displayed column order preserved");
            Assert(!query.VisibleColumns().Any(c=>c.Key==fields[1].ColumnName)&&grid.IsReadOnly,"Export excludes deleted field and OFF remains read-only");
            Assert(!Get<ObservableCollection<FieldDefinition>>(dialog,"fields").Any(f=>f.Id==fields[1].Id)&&!delete.IsEnabled,"Manager list/selection synchronized");
            Assert(settings.HiddenQueryFields(db.CurrentPath!).SetEquals(new[]{fields[3].Id}),"Only deleted hidden-field setting removed");
            Assert(query.Model.Count==2,"Search/filter removal restores remaining matching records");
            string unchanged=Dump(db);int backups=Directory.GetFiles(Path.Combine(root,"data","Backups")).Length;
            Get<TextBox>(dialog,"name").Text="미저장 신규 항목";Click(Get<Button>(dialog,"applyButton"));Click(delete);EntryUiWait.Wait(dialog.DeletionTask);
            Assert(Dump(db)==unchanged&&Directory.GetFiles(Path.Combine(root,"data","Backups")).Length==backups,"Deleting unsaved draft touches no DB or backup");
            list.SelectedItem=Get<ObservableCollection<FieldDefinition>>(dialog,"fields").Single(f=>f.Id==fields[2].Id);Click(delete);EntryUiWait.Wait(dialog.DeletionTask);EntryUiWait.Wait(query.QueryTask);
            Assert(((ComboBox)query.FindName("StatisticsField")).Items.Count==0&&query.Model.Statistics is null,"Deleted numeric statistics target cleared");
            list.SelectedItem=Get<ObservableCollection<FieldDefinition>>(dialog,"fields").Single(f=>f.Id==fields[0].Id);Click(delete);EntryUiWait.Wait(dialog.DeletionTask);EntryUiWait.Pump();
            Assert(query.Model.DateFields.Count==0&&query.Model.Result is null&&entry.Model.DateFields.Count==0,"Deleting last date safely clears period lookup while preserving records");
            Assert(Convert.ToInt64(Sql(db,"SELECT count(*) FROM DiaryRecords"))==2,"UI field deletion never deletes diary rows");
        }
        finally{if(dialog is not null){dialog.DiscardConfirmation=_=>true;dialog.Close();}entry.Dispose();query.Model?.Discard();query.Dispose();window.Close();}
    }
}
