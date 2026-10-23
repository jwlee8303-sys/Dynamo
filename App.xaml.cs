using System.Configuration;
using System.Data;
using System.Windows;

namespace Dynamo
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        public static DatabaseSettings Settings { get; } = new();
        public static DatabaseManager Database { get; } = new(Settings);
    }

}
