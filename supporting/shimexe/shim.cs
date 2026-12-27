// spell-checker:ignore (names) Deno choco (people) Roy Ivy III * rivy (types) RCDATA STARTUPINFO Unmanaged VERSIONINFO (vars) passthru shimgen noop waitforexit usetargetworkingdirectory

// NOTE: C#v5 code restricted (for no-dependency builds on Win10/Win11)

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Runtime.InteropServices;

// embeds a Win32 VERSIONINFO resource (visible in Explorer's file Properties > Details tab);
// readable at runtime via `FileVersionInfo.GetVersionInfo(path)` or assembly reflection
[assembly: AssemblyTitle("SHIM [see `--shimgen-help`]")] // == FileDescription (shown by Explorer/Task Manager)
[assembly: AssemblyDescription("generic command shim (used by Scoop)")]
[assembly: AssemblyProduct("Scoop")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace shim
{

	class Program
	{
		[DllImport("kernel32.dll", SetLastError = true)]
		static extern bool CreateProcess(string lpApplicationName,
				string lpCommandLine, IntPtr lpProcessAttributes,
				IntPtr lpThreadAttributes, bool bInheritHandles,
				uint dwCreationFlags, IntPtr lpEnvironment, string lpCurrentDirectory,
				[In] ref STARTUPINFO lpStartupInfo,
				out PROCESS_INFORMATION lpProcessInformation);

		[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
		struct STARTUPINFO
		{
			public Int32 cb;
			public string lpReserved;
			public string lpDesktop;
			public string lpTitle;
			public Int32 dwX;
			public Int32 dwY;
			public Int32 dwXSize;
			public Int32 dwYSize;
			public Int32 dwXCountChars;
			public Int32 dwYCountChars;
			public Int32 dwFillAttribute;
			public Int32 dwFlags;
			public Int16 wShowWindow;
			public Int16 cbReserved2;
			public IntPtr lpReserved2;
			public IntPtr hStdInput;
			public IntPtr hStdOutput;
			public IntPtr hStdError;
		}

		[StructLayout(LayoutKind.Sequential)]
		internal struct PROCESS_INFORMATION
		{
			public IntPtr hProcess;
			public IntPtr hThread;
			public int dwProcessId;
			public int dwThreadId;
		}

		[DllImport("kernel32.dll", SetLastError = true)]
		static extern UInt32 WaitForSingleObject(IntPtr hHandle, UInt32 dwMilliseconds);
		const UInt32 INFINITE = 0xFFFFFFFF;

		[DllImport("kernel32.dll", SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		static extern bool CloseHandle(IntPtr hObject);

		[DllImport("kernel32.dll", SetLastError = true)]
		[return: MarshalAs(UnmanagedType.Bool)]
		static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

		[DllImport("kernel32.dll", SetLastError = true)]
		private static extern bool SetConsoleCtrlHandler(ConsoleCtrlHandlerFn handler, bool add);

		// used to read an embedded SHIM_CONFIG resource (written by `shimgen --embed`), if present
		[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
		static extern IntPtr GetModuleHandle(string lpModuleName);

		[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
		static extern IntPtr FindResource(IntPtr hModule, string lpName, IntPtr lpType);

		[DllImport("kernel32.dll", SetLastError = true)]
		static extern IntPtr LoadResource(IntPtr hModule, IntPtr hResInfo);

		[DllImport("kernel32.dll", SetLastError = true)]
		static extern IntPtr LockResource(IntPtr hResData);

		[DllImport("kernel32.dll", SetLastError = true)]
		static extern uint SizeofResource(IntPtr hModule, IntPtr hResInfo);

		const int RT_RCDATA = 10;
		static readonly IntPtr RT_RCDATA_PTR = (IntPtr)RT_RCDATA;
		const string ShimConfigResourceName = "SHIM_CONFIG"; // must match `shimgen`'s embedded resource name

		// recursion guard: each shim tracks its own nesting depth in an inherited environment variable,
		// keyed by shim name + hash of the shim's full path (eg, `SHIM_DEPTH_jq_1A2B3C4D`); this catches
		// loops through other launchers (eg, a mise shim falling back to PATH and finding this shim again)
		const string GuardVariablePrefix = "SHIM_DEPTH_";
		const int DefaultMaxDepth = 8;
		const int RecursionLimitExitCode = 1;

		enum CtrlSignalType
		{
			CTRL_C_EVENT = 0,
			CTRL_BREAK_EVENT = 1,
			CTRL_CLOSE_EVENT = 2,
			CTRL_LOGOFF_EVENT = 5,
			CTRL_SHUTDOWN_EVENT = 6
		}

		private delegate bool ConsoleCtrlHandlerFn(CtrlSignalType signal);

		private static bool ConsoleCtrlHandler(CtrlSignalType signal)
		{
			switch (signal)
			{
				case CtrlSignalType.CTRL_C_EVENT:
				case CtrlSignalType.CTRL_BREAK_EVENT:
				case CtrlSignalType.CTRL_CLOSE_EVENT:
				case CtrlSignalType.CTRL_LOGOFF_EVENT:
				case CtrlSignalType.CTRL_SHUTDOWN_EVENT:
					return true; // signal was handled
				default:
					return false; // signal was *not* handled
			}
		}

		static int Main(/* string[] args */)
		{
			var exe = Assembly.GetExecutingAssembly().Location;
			var dir = Path.GetDirectoryName(exe);
			var name = Path.GetFileNameWithoutExtension(exe);

			// external config files, in precedence order: `NAME.exe.shim-config` (full file name; primary), then `NAME.shim`
			// (Scoop's; for backward compatibility)
			var configCandidates = new[] { exe + ".shim-config", Path.Combine(dir, name + ".shim") };
			var configPath = configCandidates[configCandidates.Length - 1];
			foreach (var candidate in configCandidates)
			{
				if (File.Exists(candidate)) { configPath = candidate; break; }
			}

			// create command line for shim target
			var commandLine = Environment.CommandLine;
			var commandWords = GetWords(commandLine);
			var arg0 = commandWords.Count > 0 ? commandWords[0].ToString().Trim() : null;

			// recognized shim-only flags (`choco`-shimgen-style); consumed here and stripped before
			// building the target's command line -- ref: <https://github.com/chocolatey/shimgen> "Shim Arguments"
			// * each flag has two spellings: `--shimgen-NAME` (Chocolatey's) and the shorter `--shim-NAME`
			bool shimgenHelp = false, shimgenLog = false, shimgenWaitForExit = false, shimgenExit = false,
				shimgenGui = false, shimgenUseTargetWorkingDirectory = false, shimgenNoop = false;

			var commandPassthruArgs = commandWords.Count > 1 ? commandLine.Substring(commandWords[1].Index) : null;
			if (commandPassthruArgs != null)
			{
				var baseIndex = commandWords[1].Index;
				// walk in reverse so removing a span doesn't disturb the (still original-commandLine-relative)
				// indices of the spans not yet processed
				for (var i = commandWords.Count - 1; i >= 1; i--)
				{
					var isFlag = true;
					switch (ShimFlagName(commandWords[i].Value))
					{
						case "help": shimgenHelp = true; break;
						case "log": shimgenLog = true; break;
						case "waitforexit": shimgenWaitForExit = true; break;
						case "exit": shimgenExit = true; break;
						case "gui": shimgenGui = true; break;
						case "usetargetworkingdirectory": shimgenUseTargetWorkingDirectory = true; break;
						case "noop": shimgenNoop = true; break;
						case "dry-run": shimgenNoop = true; break;
						default: isFlag = false; break;
					}
					if (isFlag)
					{
						commandPassthruArgs = commandPassthruArgs.Remove(commandWords[i].Index - baseIndex, commandWords[i].Length);
					}
				}
				commandPassthruArgs = commandPassthruArgs.Trim();
				if (commandPassthruArgs.Length == 0) commandPassthruArgs = null;
			}

			// config is read from an embedded SHIM_CONFIG resource, if present (see `shimgen --embed`);
			// o/w fall back to an external config file (`NAME.exe.shim-config` or `NAME.shim`)
			var configText = GetEmbeddedConfigText();
			var configSource = configText != null ? "embedded in " + exe : configPath;
			if (configText == null)
			{
				if (File.Exists(configPath))
				{
					configText = File.ReadAllText(configPath);
				}
				else if (shimgenHelp)
				{
					configSource = null; // help is still shown, reporting the missing config
				}
				else
				{
					Console.Error.WriteLine("Couldn't find " + Path.GetFileName(exe) + ".shim-config (or " + name + ".shim) in " + dir);
					return 1;
				}
			}

			var config = ParseConfig(configText ?? "");
			var configuredPath = Get(config, "path");
			var pathOfTarget = string.IsNullOrEmpty(configuredPath) ? null : Path.Combine(dir, configuredPath).Trim();
			var additionalTargetArgs = Get(config, "args");
			var envEntries = ParseEnvEntries(configText ?? "");

			// recursion guard (per shim); max depth precedence: config `max_depth` > env `SHIM_MAX_DEPTH` > default
			// * a max depth of 0 (or less) disables the guard
			var guardVariable = GuardVariableName(name, exe);
			var maxDepth = DefaultMaxDepth;
			var maxDepthSource = "default";
			int parsedMaxDepth;
			if (int.TryParse((Environment.GetEnvironmentVariable("SHIM_MAX_DEPTH") ?? "").Trim(), out parsedMaxDepth)) { maxDepth = parsedMaxDepth; maxDepthSource = "from SHIM_MAX_DEPTH"; }
			if (int.TryParse((Get(config, "max_depth") ?? "").Trim(), out parsedMaxDepth)) { maxDepth = parsedMaxDepth; maxDepthSource = "from max_depth"; }
			int inheritedDepth;
			if (!int.TryParse((Environment.GetEnvironmentVariable(guardVariable) ?? "").Trim(), out inheritedDepth) || inheritedDepth < 0) inheritedDepth = 0;
			var depth = inheritedDepth + 1;

			if (shimgenHelp)
			{
				WriteHelp(name, Path.GetFileName(exe), configSource, configText, pathOfTarget, guardVariable, inheritedDepth, maxDepth, maxDepthSource);
				return 0;
			}

			if (pathOfTarget == null)
			{
				Console.Error.WriteLine("shim: ERR!: no `path` in the shim config (" + configSource + ")");
				return 1;
			}

			if (maxDepth > 0 && depth > maxDepth)
			{
				Console.Error.WriteLine("shim: ERR!: recursion limit exceeded for '" + name + "' (depth " + depth + " > max " + maxDepth + ")");
				Console.Error.WriteLine("shim: shim   : " + exe);
				Console.Error.WriteLine("shim: target : " + pathOfTarget);
				Console.Error.WriteLine("shim: the target (or something it runs) is resolving back to this shim; use an absolute target path,");
				Console.Error.WriteLine("shim: or raise the limit with `max_depth = N` in the shim config or `SHIM_MAX_DEPTH=N` (0 disables)");
				return RecursionLimitExitCode;
			}

			var si = new STARTUPINFO();
			var pi = new PROCESS_INFORMATION();

			var targetArgs = additionalTargetArgs ?? ""; // prefix position

			// act as an optional, generic shimmer with pass-thru:
			// .. leave current SHIM info, if present and for SHIM_TARGETs != our direct target
			// .. o/w place SHIM info in the environment
			// * allows wrapper shell scripts to set up SHIM info for a secondary target (ie, useful for script runners, such as `deno`)
			var envShimTarget = Environment.GetEnvironmentVariable("SHIM_TARGET");
			var envShimARG0 = Environment.GetEnvironmentVariable("SHIM_ARG0");
			var envShimARGS = Environment.GetEnvironmentVariable("SHIM_ARGS");
			var shimTarget = envShimTarget != null ? envShimTarget.Trim() : null;
			var shimTargetIsEmpty = string.IsNullOrEmpty(shimTarget);
			var shimTargetIsMe = shimTarget == arg0;
			var shimTargetIsMine = shimTarget == pathOfTarget;
			var passthruArgs = shimTargetIsMe ? envShimARGS : commandPassthruArgs;
			if (shimTargetIsEmpty || shimTargetIsMe || shimTargetIsMine)
			{
				// reset SHIM info variables
				// ... except ...
				// * SHIM_EXEC is a SHIM implementation detail (and may be removed in the future)
				// * SHIM_PIPE is impossible to set up from an application; it must be done from a BAT/CMD script
				// * SHIM_ARG0 is a pass-through for `shimTargetIsMe == true`
				// * SHIM_ARGS is a pass-through for `shimTargetIsMe == true`
				// * SHIM_ARGS is a pass-through for `shimTargetIsMine == true` (ToDO: any need for 'additive passthru' of `additionalTargetArgs`?
				foreach (DictionaryEntry envVar in Environment.GetEnvironmentVariables())
				{
					string key = (string)envVar.Key;
					if (key.StartsWith(GuardVariablePrefix, StringComparison.OrdinalIgnoreCase)) continue; // recursion guard counters must survive
					if (string.Equals(key, "SHIM_MAX_DEPTH", StringComparison.OrdinalIgnoreCase)) continue; // ... as must the (user-set) recursion limit
					if (key.StartsWith("SHIM_"))
					{
						if (shimTargetIsMine || key == "SHIM_EXEC") continue;
						if (shimTargetIsMine || key == "SHIM_PIPE") continue;
						Environment.SetEnvironmentVariable(key, null);
					}
				}
				Environment.SetEnvironmentVariable("SHIM_TARGET", pathOfTarget);
				if (shimTargetIsMe)
				{
					Environment.SetEnvironmentVariable("SHIM_ARG0", !(string.IsNullOrEmpty(envShimARG0)) ? envShimARG0 : null);
				}
				else
				{
					Environment.SetEnvironmentVariable("SHIM_ARG0", !(string.IsNullOrEmpty(arg0)) ? arg0 : null);
				}
				Environment.SetEnvironmentVariable("SHIM_ARGS", !(string.IsNullOrEmpty(passthruArgs)) ? passthruArgs : null);
			}

			if (!string.IsNullOrEmpty(passthruArgs))
			{
				if (!string.IsNullOrEmpty(targetArgs)) targetArgs += " ";
				targetArgs += passthruArgs;
			}
			if (!string.IsNullOrEmpty(targetArgs)) targetArgs = " " + targetArgs;
			var cmd = "\"" + pathOfTarget + "\"" + targetArgs;

			// `--shimgen-usetargetworkingdirectory`: run with the target's own directory as the working directory
			var targetWorkingDirectory = shimgenUseTargetWorkingDirectory ? Path.GetDirectoryName(pathOfTarget) : null;

			// default: behave as a command-line program (wait for the target to exit);
			// `--shimgen-gui`/`--shimgen-exit` request an immediate return; `--shimgen-waitforexit` always wins
			var waitForExit = true;
			if (shimgenGui) waitForExit = false;
			if (shimgenExit) waitForExit = false;
			if (shimgenWaitForExit) waitForExit = true;

			// apply configured environment changes (in config order, so later entries may reference earlier ones)
			// * set/clear happens in this process; the target inherits it (`lpEnvironment: IntPtr.Zero`)
			// * applied before any logging, so `--shimgen-log`/`--shimgen-noop` show the environment the target gets
			var envApplied = new List<KeyValuePair<string, string>>();
			foreach (var entry in envEntries)
			{
				var value = string.IsNullOrEmpty(entry.Value) ? null : Environment.ExpandEnvironmentVariables(entry.Value);
				if (string.IsNullOrEmpty(value)) value = null;
				Environment.SetEnvironmentVariable(entry.Key, value);
				envApplied.Add(new KeyValuePair<string, string>(entry.Key, value));
			}

			// record this shim's nesting depth for the target (and its descendants)
			Environment.SetEnvironmentVariable(guardVariable, depth.ToString());

			if (shimgenLog || shimgenNoop)
			{
				Console.WriteLine("shim: target command    : " + cmd);
				Console.WriteLine("shim: working directory : " + (targetWorkingDirectory ?? "(inherited)"));
				Console.WriteLine("shim: wait for exit     : " + (waitForExit ? "yes" : "no"));
				Console.WriteLine("shim: config            : " + configSource);
				Console.WriteLine("shim: recursion limit   : " + (maxDepth > 0 ? maxDepth + " (" + maxDepthSource + ")" : "none (" + maxDepthSource + ")"));
				foreach (var entry in envApplied)
				{
					if (entry.Value == null) Console.WriteLine("shim: env clear         : " + entry.Key);
					else Console.WriteLine("shim: env set           : " + entry.Key + "=" + entry.Value);
				}
				var shimVariables = new List<string>();
				foreach (DictionaryEntry envVar in Environment.GetEnvironmentVariables())
				{
					var key = (string)envVar.Key;
					if (key.StartsWith("SHIM_", StringComparison.OrdinalIgnoreCase)) shimVariables.Add(key + "=" + envVar.Value);
				}
				shimVariables.Sort(StringComparer.OrdinalIgnoreCase);
				foreach (var line in shimVariables) Console.WriteLine("shim: SHIM_* variable   : " + line);
			}

			if (shimgenNoop)
			{
				return 0;
			}

			// setup "ignore" response for Ctrl-C and other signals (to allow unalloyed handling by shim target)
			// ref: [Console Control Handlers](https://docs.microsoft.com/en-us/windows/console/console-control-handlers)
			// ref: [CTRL-C and CTRL-BREAK Signals](https://docs.microsoft.com/en-us/windows/console/ctrl-c-and-ctrl-break-signals)
			// ref: [Capture Console Exit](https://stackoverflow.com/questions/474679/capture-console-exit-c-sharp)
			if (!SetConsoleCtrlHandler(ConsoleCtrlHandler, /* add handler => true */ true))
			{
				Console.Error.WriteLine("Unable to set console control handler; CTRL-C, CTRL-BREAK, ... signal behavior may be unexpected.\n");
			}

			uint exit_code = 0;

			if (!CreateProcess(null, cmd, IntPtr.Zero, IntPtr.Zero,
					bInheritHandles: true,
					dwCreationFlags: 0,
					lpEnvironment: IntPtr.Zero, // inherit parent
					lpCurrentDirectory: targetWorkingDirectory, // null => inherit parent; o/w target's own directory
					lpStartupInfo: ref si,
					lpProcessInformation: out pi))
			{
				exit_code = (uint)Marshal.GetLastWin32Error();
			}
			else
			{
				if (waitForExit)
				{
					WaitForSingleObject(pi.hProcess, INFINITE);
					GetExitCodeProcess(pi.hProcess, out exit_code);
				}

				// Close process and thread handles.
				CloseHandle(pi.hProcess);
				CloseHandle(pi.hThread);
			}

			SetConsoleCtrlHandler(ConsoleCtrlHandler, /* remove handler => false */ false);

			return (int)exit_code;
		}

		// shim flag name for `--shimgen-NAME` or `--shim-NAME` (case-insensitive), as lowercase NAME; null for any other word
		static string ShimFlagName(string word)
		{
			var w = word.ToLowerInvariant();
			if (w.StartsWith("--shimgen-")) return w.Substring("--shimgen-".Length);
			if (w.StartsWith("--shim-")) return w.Substring("--shim-".Length);
			return null;
		}

		const int HelpColumn = 32;

		// one help entry: `term` in the left column, `lines` in the right; a long `term` puts the text on the next line
		static void WriteHelpItem(string term, params string[] lines)
		{
			var left = "  " + term;
			var first = 0;
			if (left.Length < HelpColumn)
			{
				Console.WriteLine(left.PadRight(HelpColumn) + (lines.Length > 0 ? lines[0] : ""));
				first = 1;
			}
			else
			{
				Console.WriteLine(left);
			}
			for (var i = first; i < lines.Length; i++) Console.WriteLine(new string(' ', HelpColumn) + lines[i]);
		}

		// `--shimgen-help`: usage, shim options, this shim's actual configuration and resolved state, config keys, and variables
		static void WriteHelp(string name, string fileName, string configSource, string configText, string pathOfTarget, string guardVariable, int inheritedDepth, int maxDepth, string maxDepthSource)
		{
			string targetFull = null;
			if (pathOfTarget != null)
			{
				try { targetFull = Path.GetFullPath(pathOfTarget); }
				catch (Exception) { targetFull = pathOfTarget; }
			}

			Console.WriteLine(name + ": a shim that runs " + (targetFull ?? "(no target configured)"));
			Console.WriteLine();
			Console.WriteLine("Usage: " + name + " [SHIM_OPTION]... [ARG]...");
			Console.WriteLine();
			Console.WriteLine("Run the target with the configured `args`, followed by ARGs. SHIM_OPTIONs are");
			Console.WriteLine("removed from the command line wherever they appear, so the target never sees"); Console.WriteLine("them.");
			Console.WriteLine();
			Console.WriteLine("Shim options:");
			WriteHelpItem("--shimgen-help", "show this help, without running the target");
			WriteHelpItem("--shimgen-noop", "show the target command, working directory, and", "environment, without running the target");
			WriteHelpItem("--shimgen-dry-run", "same as --shimgen-noop");
			WriteHelpItem("--shimgen-log", "like --shimgen-noop, but then run the target");
			WriteHelpItem("--shimgen-exit", "return at once, without waiting for the target");
			WriteHelpItem("--shimgen-gui", "same as --shimgen-exit (for GUI apps)");
			WriteHelpItem("--shimgen-waitforexit", "wait for the target to exit (the default;", "overrides --shimgen-exit and --shimgen-gui)");
			WriteHelpItem("--shimgen-usetargetworkingdirectory", "run the target in its own directory");
			Console.WriteLine("Each option can also be spelled `--shim-NAME` (eg, `--shim-help`).");
			Console.WriteLine();

			if (configSource == null)
			{
				Console.WriteLine("Configuration: none found (no embedded config, and no " + fileName + ".shim-config or " + name + ".shim beside the shim)");
			}
			else
			{
				Console.WriteLine("Configuration (" + configSource + "):");
				var shown = 0;
				using (var reader = new StringReader(configText ?? ""))
				{
					string line;
					while ((line = reader.ReadLine()) != null)
					{
						line = line.TrimEnd();
						if (line.Length == 0) continue;
						Console.WriteLine("  " + line);
						shown++;
					}
				}
				if (shown == 0) Console.WriteLine("  (empty)");
			}
			Console.WriteLine();
			var targetState = targetFull == null ? "none (`path` is missing)" : targetFull + (File.Exists(targetFull) ? "" : " (NOT FOUND)");
			Console.WriteLine("Target   : " + targetState);
			Console.WriteLine("Recursion: current depth " + inheritedDepth + "; limit " + (maxDepth > 0 ? maxDepth.ToString() : "none") + " (" + maxDepthSource + ")");
			Console.WriteLine();
			Console.WriteLine("The configuration is embedded in the shim, or else read from " + fileName + ".shim-config");
			Console.WriteLine("beside it (or, if that is missing, from the older " + name + ".shim).");
			Console.WriteLine();
			Console.WriteLine("Configuration keys (one `key = value` per line):");
			WriteHelpItem("path = <TARGET>", "target executable; a relative path is", "relative to the shim's directory");
			WriteHelpItem("args = <ARGS>", "arguments placed before the passed-through ARGs");
			WriteHelpItem("env.NAME = <VALUE>", "set NAME for the target (applied in order; %VAR%", "references expand)");
			WriteHelpItem("env.NAME =", "remove NAME from the target's environment");
			WriteHelpItem("max_depth = <N>", "recursion limit (default " + DefaultMaxDepth + "; 0 disables)");
			Console.WriteLine();
			Console.WriteLine("Environment:");
			WriteHelpItem("SHIM_MAX_DEPTH", "recursion limit for shims without a `max_depth`");
			WriteHelpItem(guardVariable, "this shim's nesting depth (kept by the shim);", "the suffix is the first 8 hex digits of the", "SHA-256 of the shim's lowercased full path (UTF-8)");
			WriteHelpItem("SHIM_TARGET", "set for the target: the target's full path");
			WriteHelpItem("SHIM_ARG0", "set for the target: the shim name, as called");
			WriteHelpItem("SHIM_ARGS", "set for the target: the passed-through ARGs");
			Console.WriteLine();
			Console.WriteLine("Create or change shims with `shimgen` (see `shimgen --help`).");
		}

		// match words (tokens, separated by whitespace, which may have double-quoted internal whitespace)
		// ToDO: [2026-09-08; rivy] handle word splitting more robustly (see `dxx.xProcess.wordSplitCLText()`)
		static MatchCollection GetWords(string cmdLine)
		{
			const char DQ = '"';
			string DQStringReS = DQ + "[^" + DQ + "]*(" + DQ + "|$)"; // matches double-quoted string (unbalanced at end-of-line is allowed)
			string wordReS = "([^" + DQ + "\\s]+|" + DQStringReS + ")+";
			Regex wordRx = new Regex(wordReS, RegexOptions.Multiline | RegexOptions.Singleline);
			return wordRx.Matches(cmdLine);
		}

		static string Get(Dictionary<string, string> dic, string key)
		{
			string value;
			dic.TryGetValue(key, out value);
			return value;
		}

		static Dictionary<string, string> ParseConfig(string text)
		{
			var config = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			using (var reader = new StringReader(text))
			{
				string line;
				while ((line = reader.ReadLine()) != null)
				{
					var m = Regex.Match(line, @"([^=]+)=(.*)");
					if (m.Success)
					{
						config[m.Groups[1].Value.Trim()] = m.Groups[2].Value.Trim();
					}
				}
			}
			return config;
		}

		// parses `env.NAME = value` config lines, preserving order and NAME case (an empty value means "clear")
		static List<KeyValuePair<string, string>> ParseEnvEntries(string text)
		{
			var entries = new List<KeyValuePair<string, string>>();
			using (var reader = new StringReader(text))
			{
				string line;
				while ((line = reader.ReadLine()) != null)
				{
					var m = Regex.Match(line, @"^\s*env\.([^=\s]+)\s*=(.*)$", RegexOptions.IgnoreCase);
					if (m.Success)
					{
						entries.Add(new KeyValuePair<string, string>(m.Groups[1].Value, m.Groups[2].Value.Trim()));
					}
				}
			}
			return entries;
		}

		// per-shim recursion guard variable name: `SHIM_DEPTH_<name>_<HASH>`
		// * <name> == shim file name without extension, with any character outside `[A-Za-z0-9_]` replaced by `_`
		// * <HASH> == first 8 hex digits (uppercase) of SHA-256( UTF-8( lowercase( full shim path ) ) ), no trailing newline
		// * reproducible with common tools (env var names are case-insensitive on Windows, so hex case doesn't matter);
		//   any EOL (CR/LF) must be removed before hashing (`echo` adds one), so each example strips it:
		//   PowerShell: `$p='C:\path\to\shim.exe'.TrimEnd("`r","`n").ToLowerInvariant(); (Get-FileHash -Algorithm SHA256 -InputStream ([IO.MemoryStream]::new([Text.Encoding]::UTF8.GetBytes($p)))).Hash.Substring(0,8)`
		//   POSIX     : `echo 'C:\path\to\shim.exe' | tr -d '\r\n' | tr 'A-Z' 'a-z' | sha256sum | cut -c1-8`
		//   CMD       : `echo "C:\path\to\shim.exe"| tr -d "\042\r\n" | tr A-Z a-z | sha256sum | cut -c1-8` (requires coreutils; `echo` keeps the quotes, so `tr` also deletes them (`\042` == `"`); no space before `|`)
		//   NOTE: `tr A-Z a-z` lowercases ASCII only; paths with non-ASCII uppercase letters need the PowerShell version
		static string GuardVariableName(string name, string exePath)
		{
			var safeName = Regex.Replace(name ?? "", @"[^A-Za-z0-9_]", "_");
			var fullPath = Path.GetFullPath(exePath).ToLowerInvariant();
			byte[] digest;
			using (var sha = System.Security.Cryptography.SHA256.Create())
			{
				digest = sha.ComputeHash(Encoding.UTF8.GetBytes(fullPath));
			}
			var hash = new StringBuilder(8);
			for (var i = 0; i < 4; i++) hash.Append(digest[i].ToString("X2"));
			return GuardVariablePrefix + safeName + "_" + hash.ToString();
		}

		// reads the SHIM_CONFIG resource embedded in this executable (by `shimgen --embed`); returns null if absent
		static string GetEmbeddedConfigText()
		{
			var hModule = GetModuleHandle(null);
			var hResInfo = FindResource(hModule, ShimConfigResourceName, RT_RCDATA_PTR);
			if (hResInfo == IntPtr.Zero) return null;
			var size = SizeofResource(hModule, hResInfo);
			var hResData = LoadResource(hModule, hResInfo);
			if (hResData == IntPtr.Zero || size == 0) return null;
			var pData = LockResource(hResData);
			if (pData == IntPtr.Zero) return null;
			var bytes = new byte[size];
			Marshal.Copy(pData, bytes, 0, (int)size);
			return Encoding.UTF8.GetString(bytes);
		}
	}
}
