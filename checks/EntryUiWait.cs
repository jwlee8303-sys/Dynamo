using System.Windows.Threading;

static class EntryUiWait
{
    public static void Wait(Task task)
    {
        if (!task.IsCompleted)
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            var frame = new DispatcherFrame(); bool timedOut = false;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(25) };
            timer.Tick += (_, _) => { timedOut = true; frame.Continue = false; };
            _ = task.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)), TaskScheduler.Default);
            timer.Start(); Dispatcher.PushFrame(frame); timer.Stop();
            if (timedOut) throw new TimeoutException("Entry loading timed out");
        }
        task.GetAwaiter().GetResult(); Pump();
    }
    public static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
}
