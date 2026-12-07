using System;
using System.Windows;

namespace LineProductionWPF
{
    /// <summary>The full-screen window of the app. It only hosts the line panel(s) (see <see cref="LinePanel"/>).</summary>
    public partial class DashboardProduksiELRWindow : Window
    {
        public DashboardProduksiELRWindow()
        {
            InitializeComponent();
        }

        private void Window_Activated(object sender, EventArgs e) => mainPanel.FocusScan();
    }
}
