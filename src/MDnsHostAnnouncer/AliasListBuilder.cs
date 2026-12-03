using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;

using Makaretu.Dns;

using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

using YamlException = YamlDotNet.Core.YamlException;

namespace MDnsHostAnnouncer;

// creates the list of aliases to announce - from the command line arguments or from a YAML file
// validation errors are written to the console and result in null
internal class AliasListBuilder
{
	// prefix of a target in the YAML file that names a local network interface, e.g. 'interface:Ethernet'
	private const string cInterfacePrefix = "interface:";

	// alias -> IP addresses, host names or 'interface:<name>' (an empty list means: IP addresses of the current host)
	private readonly Dictionary<string, List<string>> _aliases = new(StringComparer.OrdinalIgnoreCase);

	// host name / interface target -> last resolved IPv4 addresses, to report only changes
	private readonly Dictionary<string, string> _resolvedTargets = new(StringComparer.OrdinalIgnoreCase);

	private AliasListBuilder()
	{
	}

	public static AliasListBuilder? CreateFromArguments(string alias, IEnumerable<string> ipArguments)
	{
		if (!IsValidHostName(alias))
		{
			Console.WriteLine($"AliasHostName ({alias}) is not valid ( use 2-63 chars: a-z, A-Z, 0-9 or '-' )");
			return null;
		}

		List<string> targets = [];

		int index = 1;
		foreach (string currentArg in ipArguments)
		{
			IPAddress? iPAddress = ConvertToIpAddress(currentArg);
			if (iPAddress == null)
			{
				Console.WriteLine($"({index}) '{currentArg}' is not a valid IPAddress.");
				return null;
			}
			targets.Add(iPAddress.ToString());
			index++;
		}

		AliasListBuilder builder = new();
		builder._aliases.Add(alias, targets);
		builder.PrintAliases();
		return builder;
	}

	public static AliasListBuilder? LoadFromFile(string filePath)
	{
		AliasConfigFile? aliasFile;
		try
		{
			IDeserializer deserializer = new DeserializerBuilder()
				.WithNamingConvention(CamelCaseNamingConvention.Instance)
				.WithDuplicateKeyChecking()
				.Build();
			using StreamReader reader = new(filePath);
			aliasFile = deserializer.Deserialize<AliasConfigFile?>(reader);
		}
		catch (IOException ex)
		{
			Console.WriteLine($"File '{filePath}' could not be read: {ex.Message}");
			return null;
		}
		catch (UnauthorizedAccessException ex)
		{
			Console.WriteLine($"File '{filePath}' could not be read: {ex.Message}");
			return null;
		}
		catch (YamlException ex)
		{
			Console.WriteLine($"File '{filePath}' is not valid: {ex.Message}");
			return null;
		}

		if (aliasFile?.Aliases == null || aliasFile.Aliases.Count == 0)
		{
			Console.WriteLine($"File '{filePath}' contains no aliases.");
			return null;
		}

		AliasListBuilder builder = new();
		foreach ((string targetText, string? aliasList) in aliasFile.Aliases)
		{
			if (!builder.TryAddFileEntry(targetText, aliasList, filePath))
			{
				return null;
			}
		}

		builder.PrintAliases();
		return builder;
	}

	// adds one entry of the YAML file: target -> comma separated list of alias names
	// returns false (after writing the reason to the console), if the entry is not valid
	private bool TryAddFileEntry(string targetText, string? aliasList, string filePath)
	{
		string? target = ParseFileTarget(targetText, filePath);
		if (target == null)
		{
			return false;
		}

		string[] aliasNames = (aliasList ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
		if (aliasNames.Length == 0)
		{
			Console.WriteLine($"'{targetText}' in file '{filePath}' has no alias.");
			return false;
		}

		foreach (string alias in aliasNames)
		{
			if (!IsValidHostName(alias))
			{
				Console.WriteLine($"AliasHostName ({alias}) in file '{filePath}' is not valid ( use 2-63 chars: a-z, A-Z, 0-9 or '-' )");
				return false;
			}

			// an alias may be listed for more than one IP address / host name / interface
			if (!_aliases.TryGetValue(alias, out List<string>? targets))
			{
				targets = [];
				_aliases.Add(alias, targets);
			}
			// do not add target twice
			if (!targets.Contains(target, StringComparer.OrdinalIgnoreCase))
			{
				targets.Add(target);
			}
		}
		return true;
	}

	// converts a target of the YAML file to its stored form: 'interface:<name>', normalized IP address or host name
	// returns null (after writing the reason to the console), if the target is not valid
	private static string? ParseFileTarget(string targetText, string filePath)
	{
		if (TryGetInterfaceName(targetText, out string? interfaceName))
		{
			if (interfaceName.Length == 0)
			{
				Console.WriteLine($"'{targetText}' in file '{filePath}' has no network interface name after '{cInterfacePrefix}'.");
				return null;
			}
			if (FindNetworkInterface(interfaceName) == null)
			{
				// not an error: the interface may appear later, e.g. a USB adapter
				Console.WriteLine($"Warning: network interface '{interfaceName}' does not exist (yet).");
			}
			return cInterfacePrefix + interfaceName;
		}

		if (ConvertToIpAddress(targetText) is IPAddress ipAddress)
		{
			return ipAddress.ToString();
		}

		if (IsValidTargetHostName(targetText))
		{
			return targetText;
		}

		Console.WriteLine($"'{targetText}' in file '{filePath}' is neither a valid IPAddress, nor '{cInterfacePrefix}<name>', nor a valid host name.");
		return null;
	}

	// creates one profile per alias, ready to be announced - host names are resolved to IPv4 addresses on each call
	public async Task<List<ServiceProfile>> ResolveServiceProfilesAsync(CancellationToken cancellationToken)
	{
		List<ServiceProfile> services = [];
		foreach ((string alias, List<string> targets) in _aliases)
		{
			if (targets.Count == 0)
			{
				// when no target is given: use the current host as target
				services.Add(new ServiceProfile("", alias, 0, null));
				continue;
			}

			HashSet<IPAddress> ipAddresses = [];
			foreach (string target in targets)
			{
				// the hostname of a target can resolve to multiple ipv4 addresses
				// add each one as a target-entry
				ipAddresses.UnionWith(await ResolveTargetAsync(target, cancellationToken));
			}

			// an empty list must not be passed on, it would announce the IP addresses of the current host
			if (ipAddresses.Count == 0)
			{
				Console.WriteLine($"Alias '{alias}' is skipped: no IP address available.");
				continue;
			}
			services.Add(new ServiceProfile("", alias, 0, ipAddresses));
		}
		return services;
	}

	private async Task<IPAddress[]> ResolveTargetAsync(string target, CancellationToken cancellationToken)
	{
		if (TryGetInterfaceName(target, out string? interfaceName))
		{
			return ResolveInterface(target, interfaceName);
		}

		if (ConvertToIpAddress(target) is IPAddress ipAddress)
		{
			return [ipAddress];
		}

		IPAddress[] resolvedAddresses;
		try
		{
			resolvedAddresses = await Dns.GetHostAddressesAsync(target, AddressFamily.InterNetwork, cancellationToken);
		}
		catch (SocketException ex)
		{
			Console.WriteLine($"Host name '{target}' could not be resolved: {ex.Message}");
			return [];
		}

		if (resolvedAddresses.Length == 0)
		{
			Console.WriteLine($"Host name '{target}' has no IPv4 address.");
			return [];
		}

		ReportResolvedAddresses(target, $"Host name '{target}'", resolvedAddresses);
		return resolvedAddresses;
	}

	// IPv4 and link-local IPv6 addresses currently assigned to a local network interface - read on each call, because they may change
	private IPAddress[] ResolveInterface(string target, string interfaceName)
	{
		NetworkInterface? networkInterface = FindNetworkInterface(interfaceName);
		if (networkInterface == null)
		{
			Console.WriteLine($"Network interface '{interfaceName}' does not exist.");
			_resolvedTargets.Remove(target);
			return [];
		}
		if (networkInterface.OperationalStatus != OperationalStatus.Up)
		{
			Console.WriteLine($"Network interface '{interfaceName}' is not up ({networkInterface.OperationalStatus}).");
			_resolvedTargets.Remove(target);
			return [];
		}

		// IPv4 addresses (A records) and link-local IPv6 addresses (AAAA records)
		IPAddress[] addresses = networkInterface.GetIPProperties().UnicastAddresses
			.Select(unicastAddress => unicastAddress.Address)
			.Where(address => address.AddressFamily == AddressFamily.InterNetwork || address.IsIPv6LinkLocal)
			.ToArray();
		if (addresses.Length == 0)
		{
			Console.WriteLine($"Network interface '{interfaceName}' has neither an IPv4 nor a link-local IPv6 address.");
			_resolvedTargets.Remove(target);
			return [];
		}

		ReportResolvedAddresses(target, $"Network interface '{interfaceName}'", addresses);
		return addresses;
	}

	private void ReportResolvedAddresses(string target, string description, IPAddress[] addresses)
	{
		string resolvedText = string.Join(", ", addresses.Select(address => address.ToString()).Order());
		if (!_resolvedTargets.TryGetValue(target, out string? previousText) || previousText != resolvedText)
		{
			Console.WriteLine($"{description} resolved to {resolvedText}");
			_resolvedTargets[target] = resolvedText;
		}
	}

	// matches the interface name as shown by the OS, e.g. 'Ethernet' or 'Wi-Fi' on Windows, 'eth0' on Linux
	private static NetworkInterface? FindNetworkInterface(string interfaceName)
	{
		return NetworkInterface.GetAllNetworkInterfaces()
			.FirstOrDefault(networkInterface => string.Equals(networkInterface.Name, interfaceName, StringComparison.OrdinalIgnoreCase));
	}

	private static bool TryGetInterfaceName(string target, [NotNullWhen(true)] out string? interfaceName)
	{
		if (target.StartsWith(cInterfacePrefix, StringComparison.OrdinalIgnoreCase))
		{
			interfaceName = target[cInterfacePrefix.Length..].Trim();
			return true;
		}
		interfaceName = null;
		return false;
	}

	private void PrintAliases()
	{
		foreach ((string alias, List<string> targets) in _aliases)
		{
			Console.WriteLine($"Creating alias: '{alias}'");
			if (targets.Any())
			{
				Console.WriteLine($" for IP(s) / host name(s) / interface(s)");
				foreach (string target in targets)
				{
					Console.WriteLine("  " + target);
				}
			}
			else
			{
				Console.WriteLine($" for current host");
			}
		}
	}

	private static IPAddress? ConvertToIpAddress(string currentArg)
	{
		IPAddress.TryParse(currentArg, out IPAddress? result);
		return result;
	}

	// this is a simplified check - not all DNS implementations have the same requirements
	private static bool IsValidHostName(string alias)
	{
		if (Regex.Match(alias, "^[A-Z0-9\\-]*$", RegexOptions.IgnoreCase).Success == false)
		{
			return false;
		}
		if (alias.Length < 2 || alias.Length > 63)
		{
			return false;
		}
		return true;
	}

	// host name (optionally with domain, e.g. 'nas' or 'nas.fritz.box') that is resolved via DNS
	private static bool IsValidTargetHostName(string hostName)
	{
		if (hostName.Length > 253)
		{
			return false;
		}
		if (Regex.Match(hostName, "^[A-Z0-9]([A-Z0-9\\-]{0,61}[A-Z0-9])?(\\.[A-Z0-9]([A-Z0-9\\-]{0,61}[A-Z0-9])?)*$", RegexOptions.IgnoreCase).Success == false)
		{
			return false;
		}
		// a numeric last label is a mistyped IP address like '192.168.1.999', not a host name
		string lastLabel = hostName[(hostName.LastIndexOf('.') + 1)..];
		if (lastLabel.All(char.IsAsciiDigit))
		{
			return false;
		}
		return true;
	}
}
