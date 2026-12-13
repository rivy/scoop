// spell-checker:ignore (names) Roy Ivy III * rivy (types) RCDATA (vars) shimgen outpath

// NOTE: C#v5 code restricted (for no-dependency builds on Win10/Win11)

using System;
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
	// by default, writes a sidecar `name.shim` config file (matching Scoop's current shim.exe behavior);
	// with --embed, instead writes the config directly into the shim exe's own SHIM_CONFIG resource
	class ShimGen
	{
		[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
		static extern IntPtr BeginUpdateResource(string pFileName, bool bDeleteExistingResources);

		[DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
		static extern bool UpdateResource(IntPtr hUpdate, IntPtr lpType, string lpName, ushort wLanguage, byte[] lpData, uint cbData);

		[DllImport("kernel32.dll", SetLastError = true)]
		static extern bool EndUpdateResource(IntPtr hUpdate, bool fDiscard);

		const int RT_RCDATA = 10;
		const string ShimConfigResourceName = "SHIM_CONFIG"; // must match `shim.cs`'s embedded resource name
		const ushort LANG_NEUTRAL = 0;

		const string TemplateResourceName = "shim.exe"; // must match the `csc /resource:` identifier in build.ps1

		// options that take a value
		static readonly string[] ValueOptions = { "--output", "-o", "--path", "-p", "--args", "-a", "--template", "--exclude", "-x", "--env", "-e", "--max-depth" };

		static void WriteUsage()
		{
			Console.Error.WriteLine("usage: shimgen [OPTIONS] TARGET [SHIM_NAME]   (like `ln TARGET LINK_NAME`)");
			Console.Error.WriteLine("  TARGET             target executable; a bare name (no `\\`, `/`, or `:`; eg, `jq`) is found on PATH (`.exe`/`.com`; must match exactly once),");
			Console.Error.WriteLine("                     o/w the path is relative to the current directory (use `.\\name.exe` for a file there)");
			Console.Error.WriteLine("  SHIM_NAME          shim to create; if missing, the TARGET base name in the current directory; if a directory (or ending in `\\`),");
			Console.Error.WriteLine("                     the TARGET base name in that directory; without an executable (PATHEXT) extension, TARGET's extension is added");
			Console.Error.WriteLine("                     (`.exe`, unless TARGET is a `.com`)");
			Console.Error.WriteLine("OPTIONS");
			Console.Error.WriteLine("  --path <target>    alternative to the TARGET argument");
			Console.Error.WriteLine("  --output <shim>    alternative to the SHIM_NAME argument");
			Console.Error.WriteLine("  --exclude <dir>    skip <dir> when finding a bare-name target on PATH (repeatable; the shim's own directory is always skipped)");
			Console.Error.WriteLine("  --relative         store the target path relative to the shim's directory (default: absolute)");
			Console.Error.WriteLine("  --args \"<args>\"    arguments inserted before any passed-through arguments");
			Console.Error.WriteLine("  --env NAME=VALUE   set NAME for the target (repeatable; %VAR% references expand at run time); `NAME=` clears NAME");
			Console.Error.WriteLine("  --max-depth N      per-shim recursion limit (default 8; 0 disables)");
			Console.Error.WriteLine("  --embed            embed the config in the shim (default: sidecar `SHIM_NAME.shim` file)");
			Console.Error.WriteLine("  --template <exe>   shim template (default: the `shim.exe` embedded in shimgen)");
			Console.Error.WriteLine("  --noop             show the resolved shim, target, and configuration, without writing anything");
		}

		static int Main(string[] args)
		{
			string output = null, path = null, targetArgs = null, template = null, maxDepth = null;
			bool embed = false, relative = false, noop = false, optionsDone = false;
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
					Console.Error.WriteLine("shimgen: ERR!: missing value for " + args[i]);
					return 1;
				}
				switch (args[i])
				{
					case "--":
						optionsDone = true;
						break;
					case "--help":
					case "-h":
						WriteUsage();
						return 0;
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
					case "--relative":
						relative = true;
						break;
					case "--exclude":
					case "-x":
						excludeDirs.Add(args[++i]);
						break;
					case "--noop":
						noop = true;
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
								Console.Error.WriteLine("Invalid --env specification: " + spec);
								return 1;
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
								Console.Error.WriteLine("Invalid --max-depth value: " + maxDepth);
								return 1;
							}
						}
						break;
					default:
						Console.Error.WriteLine("Unrecognized argument: " + args[i]);
						return 1;
				}
			}

			// TARGET [SHIM_NAME] (positional), or the equivalent `--path`/`--output` options
			if (positional.Count > 2)
			{
				Console.Error.WriteLine("shimgen: ERR!: too many arguments (expected TARGET [SHIM_NAME]): " + string.Join(" ", positional.ToArray()));
				return 1;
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
				WriteUsage();
				return 1;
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
			if (File.Exists(Path.ChangeExtension(targetFull, ".shim")))
			{
				Console.Error.WriteLine("shimgen: WARN: target looks like another shim (has a sidecar `.shim`): " + targetFull);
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

			if (noop)
			{
				Console.WriteLine("shimgen: shim   : " + outputFull + (embed ? " (embedded config)" : " (sidecar config)"));
				Console.WriteLine("shimgen: target : " + targetFull);
				Console.Write(configText);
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

			if (embed)
			{
				EmbedConfig(outputFull, configText);
			}
			else
			{
				var sidecarPath = Path.Combine(outputDir, Path.GetFileNameWithoutExtension(outputFull) + ".shim");
				File.WriteAllText(sidecarPath, configText);
			}

			Console.WriteLine(outputFull + " -> " + configPath);
			return 0;
		}

		// a "bare name" has no directory or drive component (eg, `jq` or `jq.exe`) and is found via PATH
		static bool IsBareName(string path)
		{
			return path.IndexOfAny(new[] { '\\', '/', ':' }) < 0;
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

		static void EmbedConfig(string exePath, string configText)
		{
			var configBytes = Encoding.UTF8.GetBytes(configText);

			var hUpdate = BeginUpdateResource(exePath, false);
			if (hUpdate == IntPtr.Zero)
			{
				throw new InvalidOperationException("BeginUpdateResource failed (" + Marshal.GetLastWin32Error() + ")");
			}

			var ok = UpdateResource(hUpdate, (IntPtr)RT_RCDATA, ShimConfigResourceName, LANG_NEUTRAL, configBytes, (uint)configBytes.Length);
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
	}
}
