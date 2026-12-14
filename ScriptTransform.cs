using System.IO;
using System.Windows;
using System.Windows.Controls;
using ConfigEditor.Models;

namespace ConfigEditor;
public partial class MainWindow
{
    private static readonly string scriptBetaFile=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SoleConfig","script-beta.txt");
    private bool ScriptEnabled=>ReadScriptEnabled(scriptBetaFile);
    private static bool ReadScriptEnabled(string path){try{return File.ReadAllText(path)!="false";}catch{return true;}}
    private bool scriptOpening;
    internal static Button? FindButtonForScript(DependencyObject? node)=>Find<Button>(node);
    private async void OpenScript(ConfigNode? node)
    {
        if(!ScriptEnabled||scriptOpening)return;
        if(ReferenceEditor!=null){ReferenceEditor.Activate();return;}
        scriptOpening=true;
        var openingSession=Session;
        try
        {
            try
            {
                var probe=await new PythonRunner().RunAsync("result = 'ready'","",CancellationToken.None);
                if(!probe.Success||probe.Text!="ready")throw new IOException("내장 Python 확인에 실패했습니다.");
            }
            catch(Exception e)
            {
                if(ScriptTransformWindow.Ask(this,"Python 실행 환경 확인","내장 Python을 실행할 수 없습니다. 별도로 Python을 설치할 필요는 없습니다.\nSoleConfig 업데이트 또는 재설치를 확인해주세요.\n\n"+e.Message,["업데이트 확인","닫기"])==0)await CheckUpdates(true);
                return;
            }
            if(!ScriptEnabled||Session!=openingSession||ReferenceEditor!=null)return;
            if(node!=null&&document!=null&&!document.All.Contains(node)){Message.Text="대상 항목이 변경되었습니다. 다시 선택해주세요.";return;}
            if(!CommitInline()||!Csv.CommitEdit(DataGridEditingUnit.Cell,true)||!Csv.CommitEdit(DataGridEditingUnit.Row,true))return;
            if(Session is {} current&&(current.Input!=null||current.Draft!=null||current.PendingDeletes.Count>0)){Message.Text="미적용 입력·추가·삭제 항목을 먼저 확정하거나 취소해주세요.";return;}
            if(Session?.Format=="CSV"&&Csv.SelectedCells.Count>1){Message.Text="스크립트 변환은 셀 하나를 선택해주세요.";return;}
            // CSV commit reparses asynchronously; refresh before capturing a target.
            if(Session!=null&&document?.Text!=Session.Text)await Parse();
            if(Session!=openingSession){Message.Text="대상 탭이 변경되었습니다. 다시 선택해주세요.";return;}
            node=document?.All.FirstOrDefault(n=>n.Path==node?.Path);
            if(sourceMode||Session?.RawEditing==true||node is not {Editable:true,Group:false}||node.Kind=="Null")node=null;
            var vm=CreateScriptModel(node);
            var window=new ScriptTransformWindow(this,vm,WindowButtons.HorizontalAlignment==HorizontalAlignment.Right);
            await ShowReferenceWindow(window,()=>
            {
                var done=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                window.Closed+=(_,_)=>done.TrySetResult(true);window.Show();return done.Task;
            });
        }
        catch(Exception e){Message.Text=e.Message;}
        finally{scriptOpening=false;}
    }
    private static readonly string scriptAutoFile=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"SoleConfig","script-auto.txt");
    // 자동 미리보기는 기본 켬. 끄면 Ctrl+Enter/실행 버튼으로만 실행한다.
    internal static bool ReadScriptAuto(string path){try{return File.ReadAllText(path)!="false";}catch{return true;}}
    private ScriptTransformViewModel CreateScriptModel(ConfigNode? node,ScriptLibrary? library=null,bool? autoRun=null)
    {
        var session=Session;var doc=document;var baseline=session?.Text;
        var format=session?.Format;var separator=session?.Separator;var header=session?.CsvHeader;
        var structure=session?.StructureEditing;var raw=session?.RawEditing;
        var nodes=doc?.All.ToList()??[];
        // 대상: 선택한 값 + (요청 시) 같은 이름의 다른 값. 값만 바꾸므로 노드 순서는 적용 중에도 유지된다.
        var similar=node==null?[]:nodes.Where(n=>n!=node&&n.Name==node.Name&&n.Editable&&!n.Group&&n.Kind!="Null"&&n.Value.IndexOfAny(['\r','\n'])<0).Take(200).ToList();
        var all=(node==null?new List<ConfigNode>():[node]).Concat(similar).ToList();
        var indexes=all.Select(n=>nodes.IndexOf(n)).ToList();
        string Label(ConfigNode n)=>(session?.Title??"")+" / "+n.Path;
        string? Stale()
        {
            if(session==null||doc==null)return "독립 시험에서는 결과 복사만 가능합니다.";
            if(session!=Session||session.Text!=baseline||session.Format!=format||session.Separator!=separator||session.CsvHeader!=header||session.StructureEditing!=structure||session.RawEditing!=raw||session.Input!=null||session.Draft!=null||session.PendingDeletes.Count>0)return "대상 문서가 변경되었습니다. 다시 열어주세요.";
            return null;
        }
        string? Validate(int index,string value)
        {
            if(Stale() is {} stale)return stale;
            try{var candidate=doc!.Change(all[index],value);_ = new ConfigDocument(candidate,format!,session!.Separator);return null;}
            catch(Exception e){return "현재 자료형에 적용할 수 없습니다: "+e.Message;}
        }
        async Task ApplyMany(IReadOnlyList<(int Index,string Value)> changes)
        {
            if(Stale() is {} stale)throw new IOException(stale);
            var text=baseline!;
            foreach(var (index,value) in changes)
            {
                var current=new ConfigDocument(text,format!,session!.Separator).All.ElementAtOrDefault(indexes[index]);
                if(current==null||current.Path!=all[index].Path||current.Value!=all[index].Value)throw new IOException("대상 위치를 찾지 못했습니다: "+all[index].Path);
                text=new ConfigDocument(text,format!,session.Separator).Change(current,value);
            }
            _ = new ConfigDocument(text,format!,session!.Separator);
            await Apply(text);
            var target=all[changes[0].Index];
            if(session.Format=="CSV"){Csv.UpdateLayout();var n=csvRows.SelectMany(r=>r.Children).FirstOrDefault(n=>n.Path==target.Path);if(n!=null){int row=csvRows.IndexOf(n.Parent!),col=n.Parent!.Children.IndexOf(n);Csv.CurrentCell=new DataGridCellInfo(Csv.Items[row],Csv.Columns[col]);Csv.ScrollIntoView(Csv.Items[row],Csv.Columns[col]);}}
            else if(document?.All.FirstOrDefault(n=>n.Path==target.Path) is {} n)SelectNode(n,true);
        }
        ScriptTarget Target(ConfigNode n)=>new(Label(n),n.Value,n.DisplayKind);
        return new ScriptTransformViewModel(all.Take(node==null?0:1).Select(Target).ToList(),Validate,ApplyMany,library,null,autoRun??ReadScriptAuto(scriptAutoFile),similar.Select(Target).ToList(),Stale)
        {AutoRunChanged=value=>{try{Directory.CreateDirectory(Path.GetDirectoryName(scriptAutoFile)!);File.WriteAllText(scriptAutoFile,value?"true":"false");}catch{}}};
    }
}
