// spell-checker:ignore (names) Roy Ivy III * rivy (types) RCDATA (vars) shimgen outpath

// NOTE: C#v5 code restricted (for no-dependency builds on Win10/Win11)

using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

[assembly: AssemblyTitle("shimgen")]
[assembly: AssemblyDescription("creates/modifies generic command shims (used by Scoop)")]
[assembly: AssemblyProduct("Scoop")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace shimgen
{
	// creates (or modifies, by re-running against the same --output) a shim executable;
	// by default, writes the config directly into the shim exe's own SHIM_CONFIG resource (a single-file shim);
	// with --sidecar, instead writes a sidecar `name.exe.shim-config` config file (`shim.exe` also reads Scoop's `name.shim`)
	class ShimGen
	{
		[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
		static extern IntPtr BeginUpdateResource(string pFileName, bool bDeleteExistingResources);

		[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
		static extern bool UpdateResource(IntPtr hUpdate, IntPtr lpType, string lpName, ushort wLanguage, byte[] lpData, uint cbData);

		// resource ID variant (for `MAKEINTRESOURCE()` names, such as the VERSIONINFO resource ID 1)
		[DllImport("kernel32.dll", SetLastError = true, EntryPoint = "UpdateResourceW")]
		static extern bool UpdateResourceById(IntPtr hUpdate, IntPtr lpType, IntPtr lpName, ushort wLanguage, byte[] lpData, uint cbData);

		[DllImport("kernel32.dll", SetLastError = true)]
		static extern bool EndUpdateResource(IntPtr hUpdate, bool fDiscard);

		// used by `--show` to read a shim's resources without running it (the file is mapped as data only)
		[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
		static extern IntPtr LoadLibraryEx(string lpFileName, IntPtr hFile, uint dwFlags);

		[DllImport("kernel32.dll", SetLastError = true)]
		static extern bool FreeLibrary(IntPtr hModule);

		[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
		static extern IntPtr FindResource(IntPtr hModule, string lpName, IntPtr lpType);

		[DllImport("kernel32.dll", SetLastError = true)]
		static extern IntPtr LoadResource(IntPtr hModule, IntPtr hResInfo);

		[DllImport("kernel32.dll", SetLastError = true)]
		static extern IntPtr LockResource(IntPtr hResData);

		[DllImport("kernel32.dll", SetLastError = true)]
		static extern uint SizeofResource(IntPtr hModule, IntPtr hResInfo);

		const uint LOAD_LIBRARY_AS_DATAFILE = 0x02;
		const uint LOAD_LIBRARY_AS_IMAGE_RESOURCE = 0x20;

		const int RT_RCDATA = 10;
		const int RT_VERSION = 16;
		const int VersionResourceId = 1;
		const string ShimConfigResourceName = "SHIM_CONFIG"; // must match `shim.cs`'s embedded resource name
		const string ShimTemplateOriginalFilename = "shim.exe"; // `shim.exe`'s VERSIONINFO OriginalFilename (kept by shimgen)
		const ushort LANG_NEUTRAL = 0; // `csc` writes the VERSIONINFO resource as language neutral; replacing it needs the same language

		const string TemplateResourceName = "shim.exe"; // must match the `csc /resource:` identifier in build.ps1
		const string DescriptionSuffix = " (via SHIM [see `--shimgen-help`])";

		// options that take a value
		static readonly string[] ValueOptions = { "--output", "-o", "--path", "-p", "--args", "-a", "--template", "--exclude", "-x", "--env", "-e", "--max-depth", "--description", "--show" };

		// shimgen's own identity, written into each shim's config as `generator = shimgen <version>`
		// * kept in the config (sidecar or embedded) so that marking a shim never changes the shim binary
		//   (a default, sidecar shim stays a byte-for-byte copy of the template; see `--show`)
		const string GeneratorKey = "generator";
		static string Generator
		{
			get { return "shimgen " + Assembly.GetExecutingAssembly().GetName().Version; }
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

		// short usage error (to stderr), like `ln`
		static int UsageError(string message)
		{
			Console.Error.WriteLine("shimgen: " + message);
			Console.Error.WriteLine("Try `shimgen --help` for more information.");
			return 1;
		}

		static void WriteHelp()
		{
			Console.WriteLine("Create a command shim: a small program that runs TARGET, with optional added");
			Console.WriteLine("arguments and environment changes.");
			Console.WriteLine();
			Console.WriteLine("Usage: shimgen [OPTION]... TARGET SHIM_NAME");
			Console.WriteLine("       shimgen [OPTION]... TARGET");
			Console.WriteLine("       shimgen [OPTION]... TARGET DIRECTORY");
			Console.WriteLine("       shimgen --show SHIM");
			Console.WriteLine();
			Console.WriteLine("Options:");
			WriteHelpItem("-a, --args <ARGS>", "arguments to put before those passed to the shim");
			WriteHelpItem("-e, --env <NAME=VALUE>", "set NAME for the target; `NAME=` removes it", "(repeatable; %VAR% expands when the shim runs)");
			WriteHelpItem("    --max-depth <N>", "recursion limit (default 8; 0 disables)");
			WriteHelpItem("-x, --exclude <DIR>", "skip DIR when finding a bare-name TARGET on PATH", "(repeatable)");
			WriteHelpItem("    --relative", "store TARGET's path relative to the shim", "(default: absolute)");
			WriteHelpItem("    --embed", "store the configuration inside the shim", "(the default)");
			WriteHelpItem("    --sidecar", "store the configuration in a file beside the", "shim, SHIM_NAME.shim-config (eg, jq.exe.shim-config),", "leaving the shim program unchanged");
			WriteHelpItem("    --description <TEXT>", "set the shim's file description");
			WriteHelpItem("    --description-from-target", "use TARGET's file description (or file name),", "with \"" + DescriptionSuffix.Trim() + "\" added");
			WriteHelpItem("    --template <EXE>", "shim program to copy (default: shimgen's", "built-in shim.exe)");
			WriteHelpItem("-p, --path <TARGET>", "same as the TARGET argument");
			WriteHelpItem("-o, --output <SHIM_NAME>", "same as the SHIM_NAME (or DIRECTORY) argument");
			WriteHelpItem("    --noop", "show the shim, target, description, and", "configuration, without writing anything");
			WriteHelpItem("    --dry-run", "same as --noop");
			WriteHelpItem("    --show <SHIM>", "identify SHIM without running it: who made it,", "its configuration, and its target");
			WriteHelpItem("-h, --help", "show this help");
			Console.WriteLine();
			Console.WriteLine("In the 1st form, create the shim SHIM_NAME for TARGET.");
			Console.WriteLine("In the 2nd form, create the shim in the current directory, named after TARGET.");
			Console.WriteLine("In the 3rd form, create the shim in DIRECTORY, named after TARGET.");
			Console.WriteLine("In the 4th form, show what SHIM is; exit 1 if it isn't a shim. SHIM is read");
			Console.WriteLine("as data only and is never run.");
			Console.WriteLine("A SHIM_NAME without an executable (PATHEXT) extension gets TARGET's: .exe, or");
			Console.WriteLine(".com for a .com TARGET.");
			Console.WriteLine();
			Console.WriteLine("A TARGET without `\\`, `/` or `:` (eg, `jq`) is found on PATH as a .com or .exe,");
			Console.WriteLine("skipping the shim's directory; the current directory isn't searched. It must");
			Console.WriteLine("match exactly once. Any other TARGET is a path, relative to the current");
			Console.WriteLine("directory (use `.\\NAME.exe` for a file there).");
			Console.WriteLine();
			Console.WriteLine("Each shim's configuration records `" + GeneratorKey + " = shimgen <VERSION>`. With");
			Console.WriteLine("--sidecar and no description option, the shim is an unchanged copy of the");
			Console.WriteLine("shim program.");
			Console.WriteLine();
			Console.WriteLine("Running shimgen again for an existing shim replaces it and its configuration.");
			Console.WriteLine("Without --description or --description-from-target, the shim keeps the");
			Console.WriteLine("template's file description. Run a shim with `--shimgen-help` to see its");
			Console.WriteLine("options and configuration.");
		}

		static int Main(string[] args)
		{
			string output = null, path = null, targetArgs = null, template = null, maxDepth = null, description = null, show = null;
			bool embed = true, relative = false, noop = false, optionsDone = false, targetDescription = false;
			var envLines = new System.Collections.Generic.List<string>();
			var excludeDirs = new System.Collections.Generic.List<string>();
			var positional = new System.Collections.Generic.List<string>();

			for (var i = 0; i < args.Length; i++)
			{
				if (optionsDone || !args[i].StartsWith("-") || args[i] == "-")
				{
					positional.Add(args[i]);
					continue;
				}
				if (i + 1 >= args.Length && Array.IndexOf(ValueOptions, args[i]) >= 0)
				{
					return UsageError("ERR!: missing value for " + args[i]);
				}
				switch (args[i])
				{
					case "--":
						optionsDone = true;
						break;
					case "--help":
					case "-h":
						WriteHelp();
						return 0;
					case "--description":
						description = args[++i];
						break;
					case "--description-from-target":
						targetDescription = true;
						break;
					case "--output":
					case "-o":
						output = args[++i];
						break;
					case "--path":
					case "-p":
						path = args[++i];
						break;
					case "--args":
					case "-a":
						targetArgs = args[++i];
						break;
					case "--template":
						template = args[++i];
						break;
					case "--embed":
						embed = true;
						break;
					case "--sidecar":
						embed = false;
						break;
					case "--relative":
						relative = true;
						break;
					case "--exclude":
					case "-x":
						excludeDirs.Add(args[++i]);
						break;
					case "--noop":
					case "--dry-run":
						noop = true;
						break;
					case "--show":
						show = args[++i];
						break;
					case "--env":
					case "-e":
						{
							// `NAME=VALUE` sets; `NAME=` or `NAME` clears (repeatable; applied by the shim in order)
							var spec = args[++i];
							var eq = spec.IndexOf('=');
							var envName = (eq < 0 ? spec : spec.Substring(0, eq)).Trim();
							var envValue = eq < 0 ? "" : spec.Substring(eq + 1).Trim();
							if (envName.Length == 0 || envName.IndexOfAny(new[] { ' ', '\t' }) >= 0)
							{
								return UsageError("ERR!: invalid --env value (expected NAME=VALUE): " + spec);
							}
							envLines.Add("env." + envName + " = " + envValue);
						}
						break;
					case "--max-depth":
						{
							maxDepth = args[++i];
							int parsed;
							if (!int.TryParse(maxDepth, out parsed))
							{
								return UsageError("ERR!: invalid --max-depth value (expected an integer): " + maxDepth);
							}
						}
						break;
					default:
						return UsageError("ERR!: unrecognized option: " + args[i]);
				}
			}

			if (show != null)
			{
				if (positional.Count > 0 || args.Length != 2)
				{
					return UsageError("ERR!: `--show` takes only SHIM (no TARGET or other options)");
				}
				return Show(show);
			}

			// TARGET [SHIM_NAME] (positional), or the equivalent `--path`/`--output` options
			if (positional.Count > 2)
			{
				return UsageError("ERR!: too many arguments (expected TARGET [SHIM_NAME]): " + string.Join(" ", positional.ToArray()));
			}
			if (positional.Count >= 1)
			{
				if (path != null) { Console.Error.WriteLine("shimgen: ERR!: TARGET given both as an argument and with `--path`"); return 1; }
				path = positional[0];
			}
			if (positional.Count == 2)
			{
				if (output != null) { Console.Error.WriteLine("shimgen: ERR!: SHIM_NAME given both as an argument and with `--output`"); return 1; }
				output = positional[1];
			}
			if (string.IsNullOrEmpty(path))
			{
				return UsageError("ERR!: missing TARGET");
			}

			// shim directory (and name, if given), like `ln`: missing => current directory; existing directory
			// (or trailing separator) => that directory; o/w a file path (name completed after target resolution)
			string outputDir, outputName = null;
			if (string.IsNullOrEmpty(output))
			{
				outputDir = Directory.GetCurrentDirectory();
			}
			else if (Directory.Exists(output) || output.EndsWith("\\") || output.EndsWith("/"))
			{
				outputDir = Path.GetFullPath(output);
			}
			else
			{
				var outputGiven = Path.GetFullPath(output);
				outputDir = Path.GetDirectoryName(outputGiven);
				outputName = Path.GetFileName(outputGiven);
			}
			outputDir = NormalizeDir(outputDir);
			if (!Directory.Exists(outputDir))
			{
				Console.Error.WriteLine("shimgen: ERR!: shim directory doesn't exist: " + outputDir);
				return 1;
			}

			// resolve the target to a full path
			string targetFull;
			if (IsBareName(path))
			{
				excludeDirs.Add(outputDir);
				var matches = FindAllOnPath(path, excludeDirs);
				if (matches.Count == 0)
				{
					Console.Error.WriteLine("shimgen: ERR!: couldn't find '" + path + "' on PATH (excluding: " + string.Join("; ", excludeDirs.ToArray()) + ")");
					return 1;
				}
				if (matches.Count > 1)
				{
					Console.Error.WriteLine("shimgen: ERR!: '" + path + "' is ambiguous; found " + matches.Count + " matches on PATH (in PATH order):");
					foreach (var match in matches) Console.Error.WriteLine("shimgen:   " + match);
					Console.Error.WriteLine("shimgen: use `--exclude <dir>` to skip directories, or give the target as a full path");
					return 1;
				}
				targetFull = matches[0];
			}
			else
			{
				targetFull = Path.GetFullPath(path);
				if (!File.Exists(targetFull))
				{
					Console.Error.WriteLine("shimgen: WARN: target doesn't (yet) exist: " + targetFull);
				}
			}

			// complete the shim name: the TARGET base name if none given; add TARGET's extension if the name has no
			// executable (PATHEXT) extension (so `python3.12` => `python3.12.exe`); the shim is always a PE executable,
			// so only `.exe`/`.com` are inherited (eg, a `.cmd` TARGET gets a `.exe` shim)
			var targetExtGiven = Path.GetExtension(targetFull);
			var inheritedExt = (targetExtGiven.ToLowerInvariant() == ".exe" || targetExtGiven.ToLowerInvariant() == ".com") ? targetExtGiven : ".exe";
			if (outputName == null)
			{
				outputName = Path.GetFileNameWithoutExtension(targetFull) + inheritedExt;
			}
			else if (!HasExecutableExtension(outputName))
			{
				outputName += inheritedExt;
			}
			var outputFull = Path.Combine(outputDir, outputName);
			var outputExt = Path.GetExtension(outputFull).ToLowerInvariant();
			if (outputExt != ".exe" && outputExt != ".com")
			{
				Console.Error.WriteLine("shimgen: WARN: shim name doesn't end in `.exe`/`.com`, so it may not run as a program: " + outputFull);
			}

			if (string.Equals(targetFull, outputFull, StringComparison.OrdinalIgnoreCase))
			{
				Console.Error.WriteLine("shimgen: ERR!: target is the shim itself: " + targetFull);
				return 1;
			}
			var targetExt = Path.GetExtension(targetFull).ToLowerInvariant();
			if (targetExt != ".exe" && targetExt != ".com")
			{
				Console.Error.WriteLine("shimgen: WARN: target isn't an `.exe`/`.com`; the shim launches it with CreateProcess, which may not run it as expected: " + targetFull);
			}
			var targetConfig = FindExternalConfig(targetFull);
			if (targetConfig != null)
			{
				Console.Error.WriteLine("shimgen: WARN: target looks like another shim (has a config file, " + Path.GetFileName(targetConfig) + "): " + targetFull);
			}
			else if (File.Exists(targetFull) && ReadEmbeddedConfig(targetFull) != null)
			{
				Console.Error.WriteLine("shimgen: WARN: target looks like another shim (has an embedded config): " + targetFull);
			}

			var configPath = targetFull;
			if (relative)
			{
				configPath = MakeRelativePath(outputDir, targetFull);
				if (configPath == null)
				{
					Console.Error.WriteLine("shimgen: WARN: target is on a different root than the shim; storing an absolute path");
					configPath = targetFull;
				}
			}

			var configText = "path = " + configPath + "\r\n";
			if (!string.IsNullOrEmpty(targetArgs))
			{
				configText += "args = " + targetArgs + "\r\n";
			}
			if (!string.IsNullOrEmpty(maxDepth))
			{
				configText += "max_depth = " + maxDepth.Trim() + "\r\n";
			}
			foreach (var envLine in envLines)
			{
				configText += envLine + "\r\n";
			}
			configText += GeneratorKey + " = " + Generator + "\r\n";

			// shim file description (opt-in; o/w the template's is kept): `--description <text>`, or with `--description-from-target`,
			// TARGET's file description (or file name) + suffix
			if (description != null && targetDescription)
			{
				return UsageError("ERR!: use either `--description` or `--description-from-target`, not both");
			}
			if (targetDescription)
			{
				string fromTarget = null;
				try
				{
					if (File.Exists(targetFull)) fromTarget = FileVersionInfo.GetVersionInfo(targetFull).FileDescription;
				}
				catch (Exception) { /* no readable version info */ }
				if (string.IsNullOrEmpty(fromTarget) || fromTarget.Trim().Length == 0) fromTarget = Path.GetFileName(targetFull);
				description = fromTarget.Trim() + DescriptionSuffix;
			}

			if (noop)
			{
				Console.WriteLine("shimgen: shim        : " + outputFull + (embed ? " (embedded config)" : " (sidecar config)"));
				Console.WriteLine("shimgen: target      : " + targetFull);
				Console.WriteLine("shimgen: description : " + (description ?? "(template's)"));
				WriteConfigLines(configText, null);
				return 0;
			}

			byte[] templateBytes;
			if (template != null)
			{
				if (!File.Exists(template))
				{
					Console.Error.WriteLine("Couldn't find shim template at " + template);
					return 1;
				}
				templateBytes = File.ReadAllBytes(template);
			}
			else
			{
				// normally embedded directly in this exe (via `csc /resource:shim.exe`), so no external
				// shim.exe file is needed; fall back to a sibling shim.exe for dev-time flexibility
				templateBytes = GetEmbeddedTemplateBytes();
				if (templateBytes == null)
				{
					var selfDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
					var siblingTemplate = Path.Combine(selfDir, "shim.exe");
					if (!File.Exists(siblingTemplate))
					{
						Console.Error.WriteLine("Couldn't find an embedded or sibling shim.exe template");
						return 1;
					}
					templateBytes = File.ReadAllBytes(siblingTemplate);
				}
			}

			// write/overwrite the template shim exe to the output path (also covers "modify": re-running
			// shimgen against an existing --output replaces its binary and rewrites/re-embeds its config)
			File.WriteAllBytes(outputFull, templateBytes);

			// with a description, replace the shim's VERSIONINFO (keeping the template's other values); with --embed, add the config
			var versionInfo = description != null ? BuildVersionInfo(FileVersionInfo.GetVersionInfo(outputFull), description) : null;
			UpdateShimResources(outputFull, versionInfo, embed ? Encoding.UTF8.GetBytes(configText) : null);
			var externalPaths = ExternalConfigPaths(outputFull);
			var sidecarPath = externalPaths[0]; // `NAME.exe.shim-config` (primary)
			if (!embed)
			{
				File.WriteAllText(sidecarPath, configText);
			}
			foreach (var externalPath in externalPaths)
			{
				if ((embed || externalPath != sidecarPath) && File.Exists(externalPath))
				{
					Console.Error.WriteLine("shimgen: WARN: the shim's new " + (embed ? "embedded config" : Path.GetFileName(sidecarPath)) + " overrides the existing (now unused) config file: " + externalPath);
				}
			}

			Console.WriteLine(outputFull + " -> " + configPath);
			return 0;
		}

		// external config files of the shim at `shimFull`, in `shim.exe`'s precedence order:
		// `NAME.exe.shim-config` (full file name; primary, and what `--sidecar` writes), then `NAME.shim` (Scoop's; for backward compatibility)
		static string[] ExternalConfigPaths(string shimFull)
		{
			var dir = Path.GetDirectoryName(shimFull);
			return new[] { shimFull + ".shim-config", Path.Combine(dir, Path.GetFileNameWithoutExtension(shimFull) + ".shim") };
		}

		// the external config file `shim.exe` would use for the shim at `shimFull`; null if none exists
		static string FindExternalConfig(string shimFull)
		{
			foreach (var candidate in ExternalConfigPaths(shimFull))
			{
				if (File.Exists(candidate)) return candidate;
			}
			return null;
		}

		// a "bare name" has no directory or drive component (eg, `jq` or `jq.exe`) and is found via PATH
		static bool IsBareName(string path)
		{
			return path.IndexOfAny(new[] { '\\', '/', ':' }) < 0;
		}

		// `--show SHIM`: identify SHIM without running it (its resources are read with the file mapped as data only)
		// * exit 0 for a shim (this fork's `shim.exe`, a copy, or a shimgen-made shim); 1 for anything else; 2 for a missing SHIM
		static int Show(string shim)
		{
			var shimFull = Path.GetFullPath(shim);
			if (!File.Exists(shimFull) && !Path.HasExtension(shimFull))
			{
				foreach (var ext in new[] { ".exe", ".com" })
				{
					if (File.Exists(shimFull + ext)) { shimFull += ext; break; }
				}
			}
			if (!File.Exists(shimFull))
			{
				Console.Error.WriteLine("shimgen: ERR!: no such file: " + shimFull);
				return 2;
			}
			var dir = Path.GetDirectoryName(shimFull);

			// a config file itself (`NAME.exe.shim-config` or `NAME.shim`) is not a shim; point to the shim that uses it
			if (shimFull.EndsWith(".shim-config", StringComparison.OrdinalIgnoreCase) || shimFull.EndsWith(".shim", StringComparison.OrdinalIgnoreCase))
			{
				Console.Error.WriteLine("shimgen: not a shim: " + shimFull);
				var owners = new System.Collections.Generic.List<string>();
				if (shimFull.EndsWith(".shim-config", StringComparison.OrdinalIgnoreCase))
				{
					owners.Add(shimFull.Substring(0, shimFull.Length - ".shim-config".Length));
				}
				else
				{
					var stem = shimFull.Substring(0, shimFull.Length - ".shim".Length);
					owners.Add(stem + ".exe");
					owners.Add(stem + ".com");
				}
				var owner = owners.Find(File.Exists);
				Console.Error.WriteLine("shimgen: (a shim config file" + (owner != null ? "; for its shim, use `shimgen --show " + owner + "`" : ", with no shim next to it") + ")");
				return 1;
			}

			var sidecarPath = FindExternalConfig(shimFull);

			bool isProgram;
			var embeddedConfig = ReadEmbeddedConfig(shimFull, out isProgram);

			FileVersionInfo versionInfo = null;
			try { versionInfo = FileVersionInfo.GetVersionInfo(shimFull); }
			catch (Exception) { /* no readable version info */ }
			var originalFilename = versionInfo != null ? (versionInfo.OriginalFilename ?? "").Trim() : "";
			var isShimProgram = string.Equals(originalFilename, ShimTemplateOriginalFilename, StringComparison.OrdinalIgnoreCase);

			var templateBytes = GetEmbeddedTemplateBytes();
			var sameAsTemplate = templateBytes != null && SameBytes(shimFull, templateBytes);

			string configText = null, configSource = "none found";
			if (embeddedConfig != null) { configText = embeddedConfig; configSource = "embedded"; }
			else if (sidecarPath != null) { configText = File.ReadAllText(sidecarPath); configSource = sidecarPath; }

			var isShim = isProgram && (isShimProgram || sameAsTemplate || embeddedConfig != null);
			if (!isShim)
			{
				Console.Error.WriteLine("shimgen: not a shim: " + shimFull);
				if (configText != null) Console.Error.WriteLine("shimgen: (has a config file, " + Path.GetFileName(sidecarPath) + "; maybe another kind of shim)");
				return 1;
			}

			var generator = ConfigValue(configText, GeneratorKey);
			var configuredPath = ConfigValue(configText, "path");
			string target = null;
			if (!string.IsNullOrEmpty(configuredPath))
			{
				configuredPath = configuredPath.Trim('"'); // upstream Scoop writes a quoted `path`
				try { target = Path.GetFullPath(Path.Combine(dir, configuredPath)); }
				catch (Exception) { target = configuredPath; }
			}

			string program = "shim.exe";
			if (versionInfo != null && !string.IsNullOrEmpty(versionInfo.FileVersion)) program += " " + versionInfo.FileVersion;
			var comparison = templateBytes != null ? CompareWithTemplate(versionInfo, embeddedConfig != null, sameAsTemplate, templateBytes) : null;
			if (comparison != null) program += " (" + comparison + ")";

			Console.WriteLine("shimgen: shim        : " + shimFull);
			Console.WriteLine("shimgen: template    : " + program);
			var shimDescription = versionInfo != null ? (versionInfo.FileDescription ?? "").Trim() : "";
			Console.WriteLine("shimgen: description : " + (shimDescription.Length > 0 ? shimDescription : "(none)"));
			Console.WriteLine("shimgen: made by     : " + (string.IsNullOrEmpty(generator) ? "unknown (no `" + GeneratorKey + "` in the config)" : generator));
			Console.WriteLine("shimgen: config      : " + configSource);
			Console.WriteLine("shimgen: target      : " + (target == null ? "none (`path` is missing)" : target + (File.Exists(target) ? "" : " (NOT FOUND)")));
			// the rest of the config, without the lines shown above: `generator` ("made by"), and an absolute `path` ("target")
			WriteConfigLines(configText, (key, value) =>
				!string.Equals(key, GeneratorKey, StringComparison.OrdinalIgnoreCase)
				&& !(string.Equals(key, "path", StringComparison.OrdinalIgnoreCase) && string.Equals(value.Trim('"'), target, StringComparison.OrdinalIgnoreCase)));
			return 0;
		}

		// how a shim program compares with shimgen's built-in `shim.exe` (`templateBytes`), as shown by `--show`:
		// * null (nothing shown): byte-for-byte the same
		// * `modified; <changes>`: the same version, with changes shimgen makes (`description`, `embedded config`; in
		//   alphabetical order)
		// * `modified; differs in content from known built-in `shim.exe <V>``: the same version, but different bytes that
		//   no visible change explains
		// * `modified; differs in content/name from known built-in `shim.exe <V>``: another version of `shim.exe` (its
		//   description isn't compared, since another version may have had another default)
		static string CompareWithTemplate(FileVersionInfo shimInfo, bool hasEmbeddedConfig, bool sameBytes, byte[] templateBytes)
		{
			if (sameBytes) return null;

			// the template's version info, read from a temporary copy (FileVersionInfo needs a file)
			string templateVersion = null, templateDescription = null;
			var tempPath = Path.GetTempFileName();
			try
			{
				File.WriteAllBytes(tempPath, templateBytes);
				var templateInfo = FileVersionInfo.GetVersionInfo(tempPath);
				templateVersion = templateInfo.FileVersion;
				templateDescription = templateInfo.FileDescription;
			}
			catch (Exception) { /* no readable version info */ }
			finally
			{
				try { File.Delete(tempPath); }
				catch (Exception) { /* best effort */ }
			}

			var builtIn = "known built-in `shim.exe" + (string.IsNullOrEmpty(templateVersion) ? "" : " " + templateVersion) + "`";
			var shimVersion = shimInfo != null ? shimInfo.FileVersion : null;
			if (!string.Equals(shimVersion ?? "", templateVersion ?? "", StringComparison.Ordinal))
			{
				return "modified; differs in content/name from " + builtIn;
			}

			var changes = new System.Collections.Generic.List<string>();
			var shimDescription = shimInfo != null ? shimInfo.FileDescription : null;
			if (!string.Equals(shimDescription ?? "", templateDescription ?? "", StringComparison.Ordinal)) changes.Add("description");
			if (hasEmbeddedConfig) changes.Add("embedded config");
			return "modified; " + (changes.Count > 0 ? string.Join(", ", changes.ToArray()) : "differs in content from " + builtIn);
		}

		// writes each `key = value` config line as `shimgen: KEY : VALUE` (aligned with the other `shimgen: ...` lines),
		// skipping blank lines and those `include` rejects; a line without a key is shown as `config`
		static void WriteConfigLines(string configText, Func<string, string, bool> include)
		{
			if (configText == null) return;
			using (var reader = new StringReader(configText))
			{
				string line;
				while ((line = reader.ReadLine()) != null)
				{
					if (line.Trim().Length == 0) continue;
					var eq = line.IndexOf('=');
					var key = eq > 0 ? line.Substring(0, eq).Trim() : "config";
					var value = eq > 0 ? line.Substring(eq + 1).Trim() : line.Trim();
					if (include != null && !include(key, value)) continue;
					Console.WriteLine("shimgen: " + key.PadRight(11) + " : " + value);
				}
			}
		}

		// the SHIM_CONFIG resource text of the program at `path` (same lookup as `shim.exe`); null if absent
		// * the file is mapped as data only (never run); `isProgram` is false if it can't be mapped (not a PE file)
		static string ReadEmbeddedConfig(string path, out bool isProgram)
		{
			var hModule = LoadLibraryEx(path, IntPtr.Zero, LOAD_LIBRARY_AS_DATAFILE | LOAD_LIBRARY_AS_IMAGE_RESOURCE);
			isProgram = hModule != IntPtr.Zero;
			if (!isProgram) return null;
			try { return ReadTextResource(hModule, ShimConfigResourceName); }
			finally { FreeLibrary(hModule); }
		}

		static string ReadEmbeddedConfig(string path)
		{
			bool isProgram;
			return ReadEmbeddedConfig(path, out isProgram);
		}

		// UTF-8 text of the RT_RCDATA resource `name` in `hModule`; null if absent
		static string ReadTextResource(IntPtr hModule, string name)
		{
			var hResInfo = FindResource(hModule, name, (IntPtr)RT_RCDATA);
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

		// value of the last `key = value` config line for `key` (case-insensitive, like `shim.exe`); null if absent
		static string ConfigValue(string configText, string key)
		{
			if (configText == null) return null;
			string value = null;
			using (var reader = new StringReader(configText))
			{
				string line;
				while ((line = reader.ReadLine()) != null)
				{
					var eq = line.IndexOf('=');
					if (eq > 0 && string.Equals(line.Substring(0, eq).Trim(), key, StringComparison.OrdinalIgnoreCase)) value = line.Substring(eq + 1).Trim();
				}
			}
			return value;
		}

		static bool SameBytes(string path, byte[] bytes)
		{
			var info = new FileInfo(path);
			if (info.Length != bytes.Length) return false;
			var fileBytes = File.ReadAllBytes(path);
			for (var i = 0; i < bytes.Length; i++) if (fileBytes[i] != bytes[i]) return false;
			return true;
		}

		// does `name` end in an executable extension (one listed in PATHEXT)?
		static bool HasExecutableExtension(string name)
		{
			var ext = Path.GetExtension(name);
			if (string.IsNullOrEmpty(ext)) return false;
			var pathExt = Environment.GetEnvironmentVariable("PATHEXT");
			if (string.IsNullOrEmpty(pathExt)) pathExt = ".COM;.EXE;.BAT;.CMD";
			foreach (var e in pathExt.Split(';'))
			{
				if (string.Equals(e.Trim(), ext, StringComparison.OrdinalIgnoreCase)) return true;
			}
			return false;
		}

		// finds *all* matches for `name` in the PATH directories (in PATH order, without duplicates), skipping
		// `excludeDirs` (which includes the shim's own directory); without an extension, tries `.com` then `.exe`
		// (the only types CreateProcess runs directly); the current directory is intentionally *not* searched
		static System.Collections.Generic.List<string> FindAllOnPath(string name, System.Collections.Generic.List<string> excludeDirs)
		{
			var matches = new System.Collections.Generic.List<string>();
			var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var excluded = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var d in excludeDirs)
			{
				var n = NormalizeDir(d);
				if (n != null) excluded.Add(n);
			}
			var candidates = Path.HasExtension(name) ? new[] { name } : new[] { name + ".com", name + ".exe" };
			foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
			{
				var dir = NormalizeDir(Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"')));
				if (dir == null || excluded.Contains(dir)) continue;
				foreach (var candidate in candidates)
				{
					var full = Path.Combine(dir, candidate);
					if (File.Exists(full) && seen.Add(full)) matches.Add(full);
				}
			}
			return matches;
		}

		// full path without a trailing separator (null for empty/invalid entries)
		static string NormalizeDir(string dir)
		{
			if (string.IsNullOrEmpty(dir)) return null;
			try
			{
				var full = Path.GetFullPath(dir);
				var root = Path.GetPathRoot(full);
				return full.Length > root.Length ? full.TrimEnd('\\', '/') : full;
			}
			catch (Exception)
			{
				return null;
			}
		}

		// path of `targetFull` relative to `baseDir` (eg, `..\apps\jq\jq.exe`); null if they have different roots
		// * done by path segments (not System.Uri, which mangles `#`, `%`, etc in file paths)
		static string MakeRelativePath(string baseDir, string targetFull)
		{
			if (!string.Equals(Path.GetPathRoot(baseDir), Path.GetPathRoot(targetFull), StringComparison.OrdinalIgnoreCase)) return null;
			var baseParts = NormalizeDir(baseDir).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
			var targetParts = targetFull.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
			var common = 0;
			while (common < baseParts.Length && common < targetParts.Length - 1
				&& string.Equals(baseParts[common], targetParts[common], StringComparison.OrdinalIgnoreCase)) common++;
			var parts = new System.Collections.Generic.List<string>();
			for (var i = common; i < baseParts.Length; i++) parts.Add("..");
			for (var i = common; i < targetParts.Length; i++) parts.Add(targetParts[i]);
			return string.Join("\\", parts.ToArray());
		}

		// reads the `shim.exe` template bytes embedded in this executable's own managed resources
		// (via `csc /resource:shim.exe`, see build.ps1); returns null if not embedded
		static byte[] GetEmbeddedTemplateBytes()
		{
			var asm = Assembly.GetExecutingAssembly();
			using (var stream = asm.GetManifestResourceStream(TemplateResourceName))
			{
				if (stream == null) return null;
				var bytes = new byte[stream.Length];
				var offset = 0;
				while (offset < bytes.Length)
				{
					var read = stream.Read(bytes, offset, bytes.Length - offset);
					if (read <= 0) break;
					offset += read;
				}
				return bytes;
			}
		}

		// in one resource update: replaces the VERSIONINFO resource (if `versionInfo` is non-null) and writes the
		// SHIM_CONFIG resource (if `configBytes` is non-null); does nothing if both are null
		static void UpdateShimResources(string exePath, byte[] versionInfo, byte[] configBytes)
		{
			if (versionInfo == null && configBytes == null) return;

			var hUpdate = BeginUpdateResource(exePath, false);
			if (hUpdate == IntPtr.Zero)
			{
				throw new InvalidOperationException("BeginUpdateResource failed (" + Marshal.GetLastWin32Error() + ")");
			}

			var ok = true;
			if (versionInfo != null)
			{
				ok = UpdateResourceById(hUpdate, (IntPtr)RT_VERSION, (IntPtr)VersionResourceId, LANG_NEUTRAL, versionInfo, (uint)versionInfo.Length);
			}
			if (ok && configBytes != null)
			{
				ok = UpdateResource(hUpdate, (IntPtr)RT_RCDATA, ShimConfigResourceName, LANG_NEUTRAL, configBytes, (uint)configBytes.Length);
			}
			if (!ok)
			{
				var err = Marshal.GetLastWin32Error();
				EndUpdateResource(hUpdate, /* discard => */ true);
				throw new InvalidOperationException("UpdateResource failed (" + err + ")");
			}

			if (!EndUpdateResource(hUpdate, /* discard => */ false))
			{
				throw new InvalidOperationException("EndUpdateResource failed (" + Marshal.GetLastWin32Error() + ")");
			}
		}

		// builds a VS_VERSIONINFO resource from `template`'s values, with FileDescription replaced by `description`
		// * one language-neutral, Unicode (000004b0) string table, matching what `csc` writes
		// * ref: <https://learn.microsoft.com/en-us/windows/win32/menurc/vs-versioninfo>
		static byte[] BuildVersionInfo(FileVersionInfo template, string description)
		{
			var keys = new[] { "Comments", "CompanyName", "FileDescription", "FileVersion", "InternalName", "LegalCopyright", "LegalTrademarks", "OriginalFilename", "ProductName", "ProductVersion" };
			var values = new[] { template.Comments, template.CompanyName, description, template.FileVersion, template.InternalName, template.LegalCopyright, template.LegalTrademarks, template.OriginalFilename, template.ProductName, template.ProductVersion };
			var strings = new System.Collections.Generic.List<byte[]>();
			for (var i = 0; i < keys.Length; i++)
			{
				if (values[i] == null) continue;
				var text = Encoding.Unicode.GetBytes(values[i] + "\0");
				strings.Add(VersionBlock(keys[i], text, (ushort)(values[i].Length + 1), 1, null));
			}
			var stringTable = VersionBlock("000004b0", null, 0, 1, strings);
			var stringFileInfo = VersionBlock("StringFileInfo", null, 0, 1, new System.Collections.Generic.List<byte[]> { stringTable });
			var translation = VersionBlock("Translation", new byte[] { 0x00, 0x00, 0xB0, 0x04 }, 4, 0, null); // LANG_NEUTRAL, 1200 (Unicode)
			var varFileInfo = VersionBlock("VarFileInfo", null, 0, 1, new System.Collections.Generic.List<byte[]> { translation });

			var fixedInfo = new MemoryStream();
			using (var w = new BinaryWriter(fixedInfo))
			{
				w.Write(0xFEEF04BDu); // dwSignature
				w.Write(0x00010000u); // dwStrucVersion
				w.Write((uint)((template.FileMajorPart << 16) | (template.FileMinorPart & 0xFFFF)));
				w.Write((uint)((template.FileBuildPart << 16) | (template.FilePrivatePart & 0xFFFF)));
				w.Write((uint)((template.ProductMajorPart << 16) | (template.ProductMinorPart & 0xFFFF)));
				w.Write((uint)((template.ProductBuildPart << 16) | (template.ProductPrivatePart & 0xFFFF)));
				w.Write(0x3Fu); // dwFileFlagsMask
				w.Write(0u); // dwFileFlags
				w.Write(0x00040004u); // dwFileOS == VOS_NT_WINDOWS32
				w.Write(1u); // dwFileType == VFT_APP
				w.Write(0u); // dwFileSubtype
				w.Write(0u); // dwFileDateMS
				w.Write(0u); // dwFileDateLS
			}
			return VersionBlock("VS_VERSION_INFO", fixedInfo.ToArray(), 52, 0, new System.Collections.Generic.List<byte[]> { stringFileInfo, varFileInfo });
		}

		// one VERSIONINFO block: wLength, wValueLength, wType, szKey, padding, Value, padding, Children (each 32-bit aligned)
		static byte[] VersionBlock(string key, byte[] value, ushort valueLength, ushort type, System.Collections.Generic.List<byte[]> children)
		{
			var ms = new MemoryStream();
			using (var w = new BinaryWriter(ms))
			{
				w.Write((ushort)0); // wLength (set below)
				w.Write(valueLength);
				w.Write(type);
				w.Write(Encoding.Unicode.GetBytes(key + "\0"));
				if (value != null)
				{
					while (ms.Length % 4 != 0) w.Write((byte)0);
					w.Write(value);
				}
				if (children != null)
				{
					foreach (var child in children)
					{
						while (ms.Length % 4 != 0) w.Write((byte)0);
						w.Write(child);
					}
				}
				w.Flush();
				var bytes = ms.ToArray();
				bytes[0] = (byte)(bytes.Length & 0xFF);
				bytes[1] = (byte)((bytes.Length >> 8) & 0xFF);
				return bytes;
			}
		}
	}
}
