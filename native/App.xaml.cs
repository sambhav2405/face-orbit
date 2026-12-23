namespace FaceOrbit;
public partial class App : System.Windows.Application
{
    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, a) => { System.Windows.MessageBox.Show(a.Exception.Message, "Face Orbit"); a.Handled = true; };
        new Shell().Show();
    }
}
