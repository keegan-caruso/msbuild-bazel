using System;
using System.Threading;
using System.Windows.Forms;
internal static class Program
{
    [STAThread]
    private static void Main()
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA) throw new Exception("STA required");
        using var form = new Form();
        using var button = new Button { Text = "Click", Dock = DockStyle.Fill };
        using var label = new Label();
        var count = 0;
        button.Click += (_, _) => label.Text = DesktopLogic.Message.Text(++count);
        form.Controls.Add(button);
        form.Controls.Add(label);
        form.Show();
        Application.DoEvents();
        button.PerformClick();
        button.PerformClick();
        if (!form.IsHandleCreated || label.Text != DesktopLogic.Message.Text(2)) throw new Exception("WinForms event failed");
        Console.WriteLine("WINFORMS:STA:" + label.Text);
        form.Close();
    }
}
