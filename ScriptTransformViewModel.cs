using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Windows.Input;
using ConfigEditor.Models;

namespace ConfigEditor;

public sealed record ScriptTarget(string Label,string Value,string Kind);

// 표의 한 행: 적용 대상(Index>=0) 또는 결과만 보는 시험 값(Index<0).
public sealed class ScriptRow : INotifyPropertyChanged
{
    private readonly ScriptTransformViewModel owner;
    private string value;
    private bool include=true;
    internal ScriptRow(ScriptTransformViewModel owner,int index,string label,string original,string kind){this.owner=owner;Index=index;Label=label;Original=original;Kind=kind;value=original;}
    public event PropertyChangedEventHandler? PropertyChanged;
    public int Index {get;}
    public string Label {get;}
    public string Original {get;}
    public string Kind {get;}
    public bool IsTarget=>Index>=0;
    public bool IsTest=>Index<0;
    public string Value {get=>value;set{if(this.value==value)return;this.value=value;Notify();owner.RowEdited();}}
    public bool Include {get=>include;set{if(include==value)return;include=value;Notify();owner.RowIncluded();}}
    public bool Changed=>IsTarget&&Value!=Original;
    public string? Result {get;private set;}
    public string Error {get;private set;}="";
    public int ErrorLine {get;private set;}
    public string Warning {get;private set;}="";
    public string? Block {get;private set;}
    public bool Same=>IsTarget&&Result==Original;
    public bool HasResult=>Result!=null;
    public bool HasError=>Error.Length>0;
    public bool HasWarning=>Warning.Length>0;
    public bool HasBlock=>Block!=null;
    public bool Pending=>!HasResult&&!HasError;
    public string ResultText=>Result==null?"":Result.Length==0?"(빈 문자열)":Result;
    public string PendingText=>owner.Busy?"실행 중…":"—";
    public bool Applicable=>IsTarget&&Include&&HasResult&&Block==null&&!Same&&!Changed;
    internal void Clear(){Result=null;Error="";ErrorLine=0;Warning="";Block=null;Notify(null);}
    internal void Set(PythonResult r,Func<int,string,string?> validate)
    {
        Clear();
        if(!r.Success){Error=r.Error;ErrorLine=r.Line;Notify(null);return;}
        Result=r.Text;
        var w=new List<string>();
        if(Regex.IsMatch(r.Text,@"(^|\.)-\d"))w.Add("음수 자리");
        if(r.Text.Length==0)w.Add("빈 문자열");else if(r.Text!=r.Text.Trim())w.Add("앞뒤 공백");
        Warning=string.Join(" · ",w);
        if(IsTarget)Block=Changed?"시험 입력 결과 · 적용 안 됨":Same?null:validate(Index,r.Text);
        Notify(null);
    }
    internal void Notify([CallerMemberName]string? name=null)=>PropertyChanged?.Invoke(this,new(name));
}

public sealed class ScriptTransformViewModel : INotifyPropertyChanged
{
    private readonly ScriptLibrary library;
    private readonly PythonRunner runner;
    private readonly Func<int,string,string?> validate;
    private readonly Func<IReadOnlyList<(int Index,string Value)>,Task> apply;
    private readonly IReadOnlyList<ScriptTarget> similar;
    private readonly Func<string?> stale;
    private ScriptDefinition? selected;
    private string name="",description="",code="",search="",runState="",log="";
    private bool dirty,busy,choosing,ran,runFailed,autoRun,confirming,logOpen,pickerOpen,similarAdded;
    private double elapsed;
    private CancellationTokenSource? cancellation,pending;
    private Task? execution;
    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? CloseRequested;
    public event Action<int,int>? ErrorPositionRequested;
    public Func<string,string,string[],Task<int>> Confirm {get;set;}=(_,_,_)=>Task.FromResult(-1);
    public Action<string> CopyText {get;set;}=_=>{};
    public Action<bool> AutoRunChanged {get;set;}=_=>{};
    public ObservableCollection<ScriptDefinition> Scripts {get;}=[];
    public ObservableCollection<ScriptRow> Rows {get;}=[];
    private List<ScriptDefinition> all=[];
    public bool HasTarget=>Rows.Any(r=>r.IsTarget);
    public bool Idle=>!busy&&!choosing;
    public bool Busy=>busy;
    public bool CanEdit=>!choosing;
    public string SavedState=>dirty?"● 저장 안 됨":selected?.IsExample==true?"예제 · 저장하면 사본":"";
    public string Name {get=>name;set{if(Set(ref name,value)){dirty=true;Refresh();}}}
    public string Description {get=>description;set{if(Set(ref description,value)){dirty=true;Refresh();}}}
    public string Code {get=>code;set{if(Set(ref code,value)){dirty=true;Invalidate();Schedule();}}}
    public string Search {get=>search;set{if(Set(ref search,value))Filter();}}
    public string RunState {get=>runState;private set=>Set(ref runState,value);}
    public bool RunFailed {get=>runFailed;private set=>Set(ref runFailed,value);}
    public string Log {get=>log;private set{if(Set(ref log,value))Changed(nameof(LogLabel));}}
    public bool LogOpen {get=>logOpen;set{if(Set(ref logOpen,value))Changed(nameof(LogLabel));}}
    public string LogLabel=>LogOpen?"출력 닫기":Log.Length>0?"출력 ●":"출력";
    public bool PickerOpen {get=>pickerOpen;set=>Set(ref pickerOpen,value);}
    public bool AutoRun {get=>autoRun;set{if(Set(ref autoRun,value)){AutoRunChanged(value);if(value)Schedule(0);else{pending?.Cancel();Refresh();}}}}
    public bool CanAddSimilar=>similar.Count>0&&!similarAdded;
    public string SimilarLabel=>$"같은 이름 값 {similar.Count}개 추가";
    public bool? IncludeAll
    {
        get{var t=Rows.Where(r=>r.IsTarget).ToList();return t.All(r=>r.Include)?true:t.Any(r=>r.Include)?null:false;}
        set{foreach(var r in Rows.Where(r=>r.IsTarget))r.Include=value!=false;}
    }
    public bool ManyTargets=>Rows.Count(r=>r.IsTarget)>1;
    public string TargetHeader=>HasTarget?"적용 대상":"시험 값";
    public int ErrorLine=>Rows.FirstOrDefault(r=>r.HasError)?.ErrorLine??0;
    private List<ScriptRow> Applicable=>Rows.Where(r=>r.Applicable).ToList();
    public string ApplyLabel=>Applicable.Count>1?$"{Applicable.Count}개 값에 적용…":"값에 적용…";
    public string FooterHint
    {
        get
        {
            if(!HasTarget)return "대상 없음 · 결과 복사만 할 수 있습니다";
            if(busy)return "실행 중 · Esc로 중지";
            if(ran&&stale() is {} changed)return changed;
            if(!ran)return pending!=null?"수정 중 · 잠시 뒤 다시 실행합니다":"실행하면 결과를 확인할 수 있습니다 · 적용 전까지 원래 값은 그대로입니다";
            var on=Rows.Where(r=>r.IsTarget&&r.Include).ToList();
            var skip=string.Join(", ",new[]{(on.Count(r=>r.HasBlock&&!r.Changed),"적용 불가"),(on.Count(r=>r.Changed),"시험 입력"),(on.Count(r=>r.HasError),"오류"),(on.Count(r=>r.Same),"변화 없음")}.Where(x=>x.Item1>0).Select(x=>$"{x.Item1}개 {x.Item2}"));
            var block=on.FirstOrDefault(r=>r.HasBlock&&!r.Changed)?.Block;
            if(Applicable.Count==0)return on.Count==0?"적용할 값을 선택하세요":block!=null&&on.Count==1?block:"적용할 값이 없습니다"+(skip.Length>0?" · "+skip:"");
            return $"{Applicable.Count}개 적용 가능"+(skip.Length>0?" · 제외: "+skip:"")+" · 적용 전까지 원래 값 유지";
        }
    }
    public bool Confirming {get=>confirming;private set{if(Set(ref confirming,value)){Changed(nameof(NotConfirming));Changed(nameof(ConfirmText));Changed(nameof(ConfirmWarned));Changed(nameof(ConfirmLabel));}}}
    public bool NotConfirming=>!Confirming;
    public bool ConfirmWarned=>Applicable.Any(r=>r.HasWarning);
    public string ConfirmLabel=>ConfirmWarned?"그래도 적용":"적용";
    public string ConfirmText
    {
        get
        {
            var list=Applicable;if(list.Count==0)return "";
            var head=list.Count==1?$"{list[0].Label.Split(" / ").Last()}: {list[0].Original} → {(list[0].Result!.Length==0?"(빈 문자열)":list[0].Result)} · {list[0].Kind} 유지":$"{list.Count}개 값을 결과로 바꿉니다 · 자료형 유지";
            var warned=list.Count(r=>r.HasWarning);
            return head+(warned>0?$" · ⚠ 경고 {warned}개 포함":"")+"\nCtrl+Z 한 번으로 모두 되돌립니다 · 파일은 저장하지 않습니다";
        }
    }
    public ScriptDefinition? Selected {get=>selected;set{if(value!=null&&value!=selected&&Idle)_=ChooseAsync(value);}}
    public ICommand RunCommand {get;}
    public ICommand StopCommand {get;}
    public ICommand SaveCommand {get;}
    public ICommand SaveAsCommand {get;}
    public ICommand NewCommand {get;}
    public ICommand DeleteCommand {get;}
    public ICommand ReloadCommand {get;}
    public ICommand CopyCommand {get;}
    public ICommand ApplyCommand {get;}
    public ICommand ConfirmApplyCommand {get;}
    public ICommand CancelApplyCommand {get;}
    public ICommand CloseCommand {get;}
    public ICommand ErrorCommand {get;}
    public ICommand AddTestCommand {get;}
    public ICommand RemoveTestCommand {get;}
    public ICommand RestoreCommand {get;}
    public ICommand AddSimilarCommand {get;}
    public ICommand ToggleLogCommand {get;}
    public ScriptTransformViewModel(IReadOnlyList<ScriptTarget> targets,Func<int,string,string?> validate,Func<IReadOnlyList<(int Index,string Value)>,Task> apply,ScriptLibrary? library=null,PythonRunner? runner=null,bool autoRun=false,IReadOnlyList<ScriptTarget>? similar=null,Func<string?>? stale=null)
    {
        this.stale=stale??(()=>null);this.validate=validate;this.apply=apply;this.autoRun=autoRun;this.similar=similar??[];
        this.library=library??new(ScriptLibrary.DefaultRoot);this.runner=runner??new();
        for(int i=0;i<targets.Count;i++)Rows.Add(new(this,i,targets[i].Label,targets[i].Value,targets[i].Kind));
        Rows.Add(new(this,-1,"시험 값","","String"));
        RunCommand=Command(()=>{Schedule(0);return Task.CompletedTask;},()=>!choosing&&this.runner.Available);
        StopCommand=Command(()=>{pending?.Cancel();pending=null;cancellation?.Cancel();Refresh();return Task.CompletedTask;},()=>Busy||pending!=null);
        SaveCommand=Command(async()=>{await SaveAsync(false);},()=>Idle);
        SaveAsCommand=Command(async()=>{await SaveAsync(true);},()=>Idle);
        NewCommand=Command(async()=>{PickerOpen=false;if(await ResolveDirtyAsync())Load(null);},()=>Idle);
        ReloadCommand=Command(async()=>{if(await ResolveDirtyAsync()){var id=selected?.Id;await ReadAsync();Load(all.FirstOrDefault(s=>s.Id==id)??all.FirstOrDefault());}},()=>Idle);
        DeleteCommand=Command(DeleteAsync,()=>Idle&&selected is {IsExample:false});
        CopyCommand=Command(()=>{CopyText(string.Join("\n",Rows.Where(r=>r.HasResult).Select(r=>r.Result)));return Task.CompletedTask;},()=>Idle&&Rows.Any(r=>r.HasResult));
        ApplyCommand=Command(()=>{Confirming=true;return Task.CompletedTask;},()=>Idle&&pending==null&&Applicable.Count>0&&this.stale()==null);
        ConfirmApplyCommand=Command(ApplyAsync,()=>Idle&&Confirming&&Applicable.Count>0);
        CancelApplyCommand=Command(()=>{Confirming=false;return Task.CompletedTask;},()=>Confirming);
        CloseCommand=Command(CloseAsync,()=>!choosing);
        ErrorCommand=Command(p=>{if(p is ScriptRow{HasError:true} r)ErrorPositionRequested?.Invoke(r.ErrorLine,1);return Task.CompletedTask;},()=>true);
        AddTestCommand=Command(()=>{Rows.Add(new(this,-1,"시험 값","","String"));return Task.CompletedTask;},()=>CanEdit);
        RemoveTestCommand=Command(p=>{if(p is ScriptRow{IsTest:true} r&&Rows.Count(x=>x.IsTest)>1)Rows.Remove(r);Refresh();return Task.CompletedTask;},()=>CanEdit);
        RestoreCommand=Command(p=>{if(p is ScriptRow r)r.Value=r.Original;return Task.CompletedTask;},()=>CanEdit);
        AddSimilarCommand=Command(()=>
        {
            similarAdded=true;int at=Rows.Count(r=>r.IsTarget);
            for(int i=0;i<this.similar.Count;i++)Rows.Insert(at+i,new(this,targets.Count+i,this.similar[i].Label,this.similar[i].Value,this.similar[i].Kind));
            Changed(nameof(CanAddSimilar));Changed(nameof(ManyTargets));Changed(nameof(IncludeAll));Invalidate();if(autoRun)Schedule(0);return Task.CompletedTask;
        },()=>CanEdit&&CanAddSimilar);
        ToggleLogCommand=Command(()=>{LogOpen=!LogOpen;return Task.CompletedTask;},()=>true);
    }
    public async Task InitializeAsync(){choosing=true;Refresh();try{await ReadAsync();Load(all.FirstOrDefault());}finally{choosing=false;Refresh();}}
    public async Task RefreshLibraryAsync()
    {
        if(!Idle||dirty||Confirming)return;
        choosing=true;Refresh();
        try
        {
            var previous=selected;await ReadAsync();
            var current=all.FirstOrDefault(s=>s.Id==previous?.Id);
            if(previous!=current)Load(current??all.FirstOrDefault());
        }
        finally{choosing=false;Refresh();}
    }
    private async Task ReadAsync()
    {
        try{var loaded=await Task.Run(library.Load);all=loaded.Items;if(loaded.Errors.Length>0)RunState=loaded.Errors;Filter();}
        catch(Exception e){RunState=e.Message;all=ScriptLibrary.Examples.ToList();Filter();}
    }
    private void Filter()
    {Scripts.Clear();foreach(var s in all.Where(s=>(s.Name+" "+s.Description).Contains(Search,StringComparison.OrdinalIgnoreCase)))Scripts.Add(s);Changed(nameof(Selected));}
    private void Load(ScriptDefinition? item)
    {
        selected=item;name=item?.Name??"새 스크립트";description=item?.Description??"";code=item?.Code??"# value를 변환해 result에 담아주세요\nresult = value";dirty=false;
        foreach(var p in new[]{nameof(Selected),nameof(Name),nameof(Description),nameof(Code)})Changed(p);
        Invalidate();if(autoRun)Schedule(0);
    }
    private async Task ChooseAsync(ScriptDefinition item)
    {
        choosing=true;Refresh();
        try{if(await ResolveDirtyAsync()){PickerOpen=false;choosing=false;Load(item);}}catch(Exception e){RunState=e.Message;}
        finally{choosing=false;Changed(nameof(Selected));Refresh();}
    }
    private ScriptDefinition Edited()=>new(1,selected?.Id??"",Name.Trim(),Description,Code,selected?.Revision??0,selected?.CreatedAt??default,default);
    public async Task<bool> SaveAsync(bool copy)
    {
        var previous=choosing;choosing=true;Refresh();
        try
        {
            var edited=Edited();var expected=selected;
            var saved=await Task.Run(()=>library.Save(edited,expected,copy));selected=saved;name=saved.Name;dirty=false;
            await ReadAsync();Changed(nameof(Name));Changed(nameof(Selected));Refresh();return true;
        }
        catch(Exception e){RunState=e.Message;RunFailed=true;return false;}
        finally{choosing=previous;Refresh();}
    }
    private async Task<bool> ResolveDirtyAsync()
    {
        if(!dirty)return true;
        int answer=await Confirm("스크립트 변경", "저장하지 않은 코드 변경이 있습니다.",["저장","저장하지 않음","취소"]);
        return answer==1||answer==0&&await SaveAsync(false);
    }
    private async Task DeleteAsync()
    {
        var item=selected;if(item==null||item.IsExample)return;
        if(await Confirm("스크립트 삭제",item.Name+"을 삭제할까요? 현재 미저장 코드도 버려집니다.",["삭제","취소"])!=0)return;
        choosing=true;Refresh();
        try{await Task.Run(()=>library.Delete(item));await ReadAsync();choosing=false;Load(all.FirstOrDefault());}
        finally{choosing=false;Refresh();}
    }
    internal void RowEdited(){Invalidate();Schedule();}
    internal void RowIncluded(){Confirming=false;Changed(nameof(IncludeAll));Refresh();}
    // 자동 미리보기: 마지막 수정 0.6초 뒤 실행. 실행 중이면 그 실행을 멈추고 다시 시작한다.
    private void Schedule(int delay=600)
    {
        if(!autoRun&&delay!=0)return;
        pending?.Cancel();var mine=pending=new CancellationTokenSource();Refresh();
        _=Debounced(mine,delay);
    }
    private async Task Debounced(CancellationTokenSource mine,int delay)
    {
        try{await Task.Delay(delay,mine.Token);}catch(OperationCanceledException){return;}
        cancellation?.Cancel();
        if(execution!=null)try{await execution;}catch{}
        if(mine!=pending||mine.IsCancellationRequested||choosing)return;
        pending=null;execution=RunAsync();await execution;
    }
    public async Task RunAsync()
    {
        if(busy||!runner.Available)return;
        var rows=Rows.Where(r=>r.IsTarget||r.Value.Length>0).ToList();
        Invalidate();if(rows.Count==0){RunState="시험 값을 입력하세요";return;}
        busy=true;Refresh();foreach(var r in Rows)r.Notify(nameof(ScriptRow.PendingText));
        cancellation=new();var timer=System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var results=await runner.RunManyAsync(Code,rows.Select(r=>r.Value).ToList(),cancellation.Token);
            if(cancellation.IsCancellationRequested){RunState="실행을 중지했습니다";return;}
            for(int i=0;i<rows.Count;i++)rows[i].Set(results[i],validate);
            Log=results[0].Log;ran=true;elapsed=timer.Elapsed.TotalSeconds;
            int errors=rows.Count(r=>r.HasError);RunFailed=errors>0;
            RunState=errors>0?$"✕ {errors}개 오류":$"✓ {elapsed:0.00}초";
        }
        catch(Exception e){RunState=e.Message;RunFailed=true;}
        finally{busy=false;cancellation.Dispose();cancellation=null;Refresh();foreach(var r in Rows)r.Notify(nameof(ScriptRow.PendingText));}
    }
    private async Task ApplyAsync()
    {
        var list=Applicable;if(list.Count==0)return;
        if(!await ResolveDirtyAsync())return;
        foreach(var r in list)if(validate(r.Index,r.Result!) is {} error){Confirming=false;RunState=error;RunFailed=true;return;}
        choosing=true;Refresh();
        try{await apply(list.Select(r=>(r.Index,r.Result!)).ToList());CloseRequested?.Invoke();}
        catch(Exception e){RunState=e.Message;RunFailed=true;Confirming=false;}
        finally{choosing=false;Refresh();}
    }
    public async Task CloseAsync()
    {
        pending?.Cancel();pending=null;cancellation?.Cancel();if(execution!=null)try{await execution;}catch{}
        if(await ResolveDirtyAsync())CloseRequested?.Invoke();
    }
    private void Invalidate()
    {
        ran=false;Confirming=false;RunFailed=false;RunState="";Log="";
        foreach(var r in Rows)r.Clear();Refresh();
    }
    private void Refresh()
    {
        foreach(var n in new[]{nameof(Idle),nameof(Busy),nameof(CanEdit),nameof(SavedState),nameof(FooterHint),nameof(ApplyLabel),nameof(ErrorLine),nameof(HasTarget),nameof(TargetHeader),nameof(ConfirmText),nameof(ConfirmWarned),nameof(ConfirmLabel)})Changed(n);
        CommandManager.InvalidateRequerySuggested();
    }
    private void Changed([CallerMemberName]string? name=null)=>PropertyChanged?.Invoke(this,new(name));
    private bool Set<T>(ref T field,T value,[CallerMemberName]string? property=null){if(EqualityComparer<T>.Default.Equals(field,value))return false;field=value;Changed(property);return true;}
    private ICommand Command(Func<Task> action,Func<bool> can)=>Command(_=>action(),can);
    private ICommand Command(Func<object?,Task> action,Func<bool> can)=>new ScriptCommand(async p=>{try{await action(p);}catch(Exception e){RunState=e.Message;RunFailed=true;}},can);
    private sealed class ScriptCommand(Func<object?,Task> action,Func<bool> can):ICommand
    {
        private bool executing;
        public bool CanExecute(object? p)=>!executing&&can();
        public async void Execute(object? p){if(!CanExecute(p))return;executing=true;CommandManager.InvalidateRequerySuggested();try{await action(p);}finally{executing=false;CommandManager.InvalidateRequerySuggested();}}
        public event EventHandler? CanExecuteChanged{add=>CommandManager.RequerySuggested+=value;remove=>CommandManager.RequerySuggested-=value;}
    }
}
