using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace TeamBalanceArma
{
    public class Dispatch
    {
        static Dispatch()
        {
            // The native Arma host does not apply the binding redirects from the extension's DLL config.
            AppDomain.CurrentDomain.AssemblyResolve += ResolveUnsafeDependency;
        }

        private static Assembly ResolveUnsafeDependency(object sender, ResolveEventArgs args)
        {
            const string legacyUnsafe =
                "System.Runtime.CompilerServices.Unsafe, Version=4.0.4.1, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a";
            if (!string.Equals(args.Name, legacyUnsafe, StringComparison.OrdinalIgnoreCase))
                return null;

            switch (args.RequestingAssembly?.GetName().Name)
            {
                case null: // The CLR can omit the requester when JIT-compiling generic methods.
                case "System.Threading.Tasks.Extensions":
                case "System.Memory":
                case "Google.Protobuf":
                case "ZstdSharp":
                    break;
                default:
                    return null;
            }

            string directory = Path.GetDirectoryName(typeof(Dispatch).Assembly.Location);
            string path = Path.Combine(directory, "System.Runtime.CompilerServices.Unsafe.dll");
            if (!File.Exists(path))
                return null;

            const string bundledUnsafe =
                "System.Runtime.CompilerServices.Unsafe, Version=6.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a";
            return string.Equals(AssemblyName.GetAssemblyName(path).FullName, bundledUnsafe, StringComparison.OrdinalIgnoreCase)
                ? Assembly.LoadFrom(path)
                : null;
        }

        // Necessary stuff for Arma 2 to work
        [A2WASPDatabase.DllExport("_RVExtension@12", CallingConvention = CallingConvention.StdCall)]

        // ****************************************************************************
        // This is the entry point of the DLL from Arma 2, some necessary code included
        // ****************************************************************************

        // Note that the whole application works asynchronously since calling any DLL from Arma is a blocking operation!
        // Combined with high/extreme performance needs of the game and relatively slow database operations (by nature) we need to go async
        public static void RvExtension(StringBuilder output, int outputSize, [MarshalAs(UnmanagedType.LPStr)] string args)
        {
            // We need to wrap everything in a try-catch block because not using it will crash the whole server in case of a bug
            // There are nested try-catch blocks for more accurate error messages (could also throw them but this way we probably get more info about the bug)
            try
            {
                Log.Write("Database extension was called with arguments (starting from status code): "
                    + (args.StartsWith("1005,", StringComparison.Ordinal) ? "1005"
                        : args.StartsWith("1007,", StringComparison.Ordinal) ? "1007" : args), LogLevel.VERBOSE);

                // We use numeral procedure codes since it's a lot easier to handle (just numbers in input then) and we don't need that many different codes
                if (args == "1005" || args.StartsWith("1005,", StringComparison.Ordinal))
                {
                    output.Append(BalanceDiagnostics.QueueSnapshot(args));
                    return;
                }

                if (args.StartsWith("1007,", StringComparison.Ordinal))
                {
                    output.Append(BalanceDiagnostics.RecordActivity(args, DateTimeOffset.UtcNow));
                    return;
                }

                if (args.StartsWith("1001,", StringComparison.Ordinal))
                {
                    string[] fields = args.Split(',');
                    if (fields.Length != 6)
                    {
                        output.Append("[-1]");
                        return;
                    }

                    var culture = CultureInfo.InvariantCulture;
                    var style = NumberStyles.Float;
                    int side = int.Parse(fields[1], culture);
                    decimal gap = decimal.Parse(fields[2], style, culture);
                    decimal adjustment = decimal.Parse(fields[3], style, culture);
                    decimal westScore = decimal.Parse(fields[4], style, culture);
                    decimal eastScore = decimal.Parse(fields[5], style, culture);
                    output.Append(Match.QueueBalance(side, gap, adjustment, westScore, eastScore));
                    return;
                }

                List<long> arguments = SplitInput(args);

                long procedureCode = arguments[0];
                
                // This way (combined with not too many procedure codes) handling the code is a lot easier since the whole input is formatted as string containing numbers in array
                switch (procedureCode)
                {
                    case 101:
                        output.Append(PlayerSkill.RetrievePlayer(arguments));
                        break;
                    case 202:
                        output.Append(PlayerSkill.StorePlayer(arguments));
                        break;
                    case 303:
                        output.Append(Players.ListPlayersOnServer(arguments));
                        break;
                    case 404:
                        output.Append(Players.StoreSideOfPlayer(arguments));
                        break;
                    case 505:
                        output.Append(PlayerSkill.TryRetrieve(arguments));
                        break;
                    case 606:
                        output.Append(PlayerSkill.GetSideTotalSkill(arguments));
                        break;
                    case 707:
                        output.Append(PlayerSkill.TryRetrieveSideTotalSkill(arguments));
                        break;
                    case 808:
                        Players.FlushSideInfoOfAllPlayers();
                        output.Append("[1]");
                        break;
                    case 1006:
                        output.Append(arguments.Count == 2 ? Players.ClearHeadlessSide(arguments[1]) : "[-1]");
                        break;
                    case 909:
                    {
                        long mapId = arguments[1];
                        output.Append(Match.SaveMap(Match.ConvertLongToMap(mapId)));
                        break;
                    }
                }
            }
            catch (Exception error)
            {
                Log.Write("CRITICAL ERROR! " + error.ToString(), LogLevel.CRITICAL);
                output.Append("[-111,1,1]");
            };
        }

        public static List<long> SplitInput(string input)
        {
            string[] delimiter = { "," };
            int count = input.Length;
            string[] argumentsStringArray = input.Split(delimiter, count, StringSplitOptions.RemoveEmptyEntries);
            List<long> arguments = new List<long>();

            try
            {
                arguments.AddRange(Array.ConvertAll(argumentsStringArray, long.Parse));
            }
            catch (Exception error)
            {
                Log.Write("ERROR! Arguments: " + argumentsStringArray + ", error message: " + error.ToString(), LogLevel.ERROR);
            }

            Log.Write("" + argumentsStringArray, LogLevel.VERBOSE);

            return arguments;
        }
    }
}
    
