using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using ToolsMcp;
using Xunit;

[SupportedOSPlatform("windows")]
public class BatchApprovalDialogTests
{
    [DllImport("user32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern IntPtr CreateDesktopW(string name,IntPtr device,IntPtr mode,uint flags,uint access,IntPtr security);
    [DllImport("user32.dll")] private static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint thread);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    private delegate bool Visitor(IntPtr window,IntPtr arg);
    [DllImport("user32.dll")] private static extern bool EnumThreadWindows(uint thread,Visitor callback,IntPtr arg);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window,uint command);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr window,int index);
    [DllImport("user32.dll")] private static extern IntPtr GetDlgItem(IntPtr window,int id);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr window,StringBuilder text,int size);
    [DllImport("user32.dll")] private static extern IntPtr SendMessageW(IntPtr window,uint msg,IntPtr w,IntPtr l);

    [Fact] public Task IndependentWindowShowsEveryRowAndDefaultsToCancel() => OnPrivateDesktop(ShowsEveryRow);

    /** A window that cannot show the whole text has asked nobody, so its end is not the person's no. */
    [Fact] public Task AWindowThatCannotShowTheTextIsNotANo() => OnPrivateDesktop(_ => {
        var cut=Assert.Throws<InvalidOperationException>(()=>BatchApprovalDialog.Show(new("Confirm changes (1)","one\0two","Apply","Cancel"),()=>false));
        Assert.Contains("window",cut.Message);
    });

    private static async Task OnPrivateDesktop(Action<uint> verify)
    {
        if (!OperatingSystem.IsWindows()) return;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => {
            try { RunOnPrivateDesktop(verify); done.SetResult(); }
            catch(Exception e) { done.SetException(e); }
        }) { IsBackground=true };
        thread.Start();
        await done.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static string Text(IntPtr window)
    {
        var text=new StringBuilder(200);
        GetWindowTextW(window,text,text.Capacity);
        return text.ToString();
    }

    private static void RunOnPrivateDesktop(Action<uint> verify)
    {
        uint id = GetCurrentThreadId();
        var previous = GetThreadDesktop(id);
        var desktop = CreateDesktopW("McpApprovalTest"+Guid.NewGuid().ToString("N"),0,0,0,0x01ff,0);
        Assert.NotEqual(IntPtr.Zero,desktop);
        try {
            Assert.True(SetThreadDesktop(desktop));
            verify(id);
        } finally {
            SetThreadDesktop(previous);
            CloseDesktop(desktop);
        }
    }

    private static void ShowsEveryRow(uint id)
    {
        string summary = string.Join("\r\n", Enumerable.Range(1,1500).Select(n=>$"Операция {n}: T#10 → T#72"));
        string? displayed=null; IntPtr owner=(IntPtr)(-1); int defaultButton=-1; bool inFront=false; string[] texts=[];
        bool accepted=BatchApprovalDialog.Show(new("Confirm changes (1500)",summary,"Apply","Cancel"),()=>{
            EnumThreadWindows(id,(window,_)=>{
                var edit=GetDlgItem(window,100);
                if (edit==IntPtr.Zero) return true;
                owner=GetWindow(window,4); // GW_OWNER
                var text=new StringBuilder(summary.Length+1);
                GetWindowTextW(edit,text,text.Capacity);
                displayed=text.ToString();
                defaultButton=(int)(SendMessageW(window,0x0400,0,0).ToInt64() & 0xffff);
                inFront=(GetWindowLongW(window,-20) & 8)!=0; // GWL_EXSTYLE, WS_EX_TOPMOST
                texts=[Text(window),Text(GetDlgItem(window,1)),Text(GetDlgItem(window,2))];
                return false;
            },0);
            return true; // Disconnect without pressing Apply.
        });
        Assert.False(accepted);
        Assert.Equal(summary,displayed);
        Assert.Equal(IntPtr.Zero,owner);
        Assert.Equal(2,defaultButton);
        Assert.True(inFront,"the window opens behind the others");
        Assert.Equal("Confirm changes (1500)|Apply|Cancel",string.Join('|',texts));
    }
}
