using System.Windows.Forms;

namespace BioImager.Desktop;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        using var form = new AcquisitionForm();
        if (args is ["--verify-winforms-startup"])
        {
            if (form.Text != "BioImager Acquisition")
                throw new InvalidOperationException("The WinForms acquisition window did not initialize.");
            Console.WriteLine("WinForms acquisition window initialized.");
            return;
        }
        Application.Run(form);
    }
}
