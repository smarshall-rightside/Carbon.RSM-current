using HarmonyLib;
using Network;
using Newtonsoft.Json;
using ProtoBuf;
using RustServerMetrics.Config;
using RustServerMetrics.HarmonyPatches.Utility;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using UnityEngine;

namespace RustServerMetrics;

public class MetricsLogger : SingletonComponent<MetricsLogger>
{
	private const string ConfigurationPath = "HarmonyMods_Data/ServerMetrics/Configuration.json";
	private readonly static Regex PLUGIN_NAME_REGEX = new Regex(@"_|[^\w\d]");
	private readonly StringBuilder _stringBuilder = new();
	private readonly Dictionary<ulong, Action> _playerStatsActions = new();
	private readonly Dictionary<ulong, uint> _perfReportDelayCounter = new();

	private class NetworkUpdateData
	{
		public int Count;

		public long Bytes;

		public NetworkUpdateData(int count, long bytes)
		{
			Count = count;
			Bytes = bytes;
		}
	}

	private readonly Dictionary<Message.Type, NetworkUpdateData> _networkUpdates = Enum.GetValues(typeof(Message.Type))
																					   .Cast<Message.Type>()
																					   .Distinct()
																					   .ToDictionary(x => x,
																									 _ => new NetworkUpdateData(0, 0));

	private static readonly IReadOnlyDictionary<Message.Type, string> MessageTypeNames = Enum.GetValues(typeof(Message.Type))
																							 .Cast<Message.Type>()
																							 .Distinct()
																							 .ToDictionary(x => x,
																										   x => x.ToString());

	public readonly MetricsTimeStorage<MethodInfo> ServerInvokes = new("invoke_execution", LogMethodInfo);
	public readonly MetricsTimeStorage<string> ServerRpcCalls = new("rpc_calls", LogMethodName);
	public readonly MetricsTimeStorage<string> WorkQueueTimes = new("work_queue", LogMethodName);
	public readonly MetricsTimeStorage<string> ServerUpdate = new("server_update", LogMethodName);
	public readonly MetricsTimeStorage<string> TimeWarnings = new("timewarnings", LogMethodName);
	public readonly MetricsTimeStorage<string> ServerConsoleCommands = new("console_commands", (builder, command) =>
	{
		builder.Append(",command=\"");
		builder.Append(command);
	});

	public static bool IsReady;
	public bool Ready { get => IsReady; private set => IsReady = value; }
	internal ConfigData Configuration { get; private set; }

	private Uri _baseUri;
	private readonly int _performanceReportRequestId = UnityEngine.Random.Range(-2147483648, 2147483647);
	private ReportUploader _reportUploader;
	private Message.Type _lastMessageType;
	private bool _firstReportGenerated;
	private int _lastFrameID;
	private System.Diagnostics.Process _currentProcess;

	public Uri BaseUri
	{
		get
		{
			if (_baseUri != null)
			{
				return _baseUri;
			}

			_baseUri = new Uri(new Uri(Configuration.DatabaseUrl),
							   $"/write?db={Configuration.DatabaseName}&precision=ms&u={Configuration.DatabaseUser}&p={Configuration.DatabasePassword}");
			return _baseUri;
		}
	}

	#region Initialization

	internal static void Initialize()
	{
		new GameObject().AddComponent<MetricsLogger>();
	}

	internal void OnServerStarted()
	{
		RustServerMetricsLoader.__serverStarted = true;
		Debug.Log("[ServerMetrics]: FPS-only test build, skipping startup patches");
	}

	public override void Awake()
	{
		base.Awake();
		_reportUploader = gameObject.AddComponent<ReportUploader>();
		RegisterCommands();

		LoadConfiguration();
		if (!ValidateConfiguration())
		{
			return;
		}

		if (!Configuration.Enabled)
		{
			Debug.LogWarning("[ServerMetrics]: Metrics gathering has been disabled in the configuration");
			return;
		}

		StartLoggingMetrics();
		Ready = true;
	}

	public void StartLoggingMetrics()
	{
		// FPS-only test build: Performance_FPSTimer_Patch drives the only metric upload.
	}

	#endregion


	internal void OnPlayerInit(BasePlayer player)
	{
	}

	internal void OnPlayerDisconnected(BasePlayer player)
	{
		if (_playerStatsActions.TryGetValue(player.userID, out var action))
			player.CancelInvoke(action);
		_playerStatsActions.Remove(player.userID);
		_perfReportDelayCounter.Remove(player.userID);
	}

	internal void OnNetWritePacketID(Message.Type messageType)
	{
	}

	internal void OnNetWriteSend(NetWrite write, SendInfo sendInfo)
	{
	}

	internal void OnOxidePluginMetrics(Dictionary<string, double> metrics)
	{
	}

	internal void OnCarbonModuleMetrics(Dictionary<string, double> metrics)
	{
	}

	internal bool OnClientPerformanceReport(PerformanceReport clientPerformanceReport)
	{
		return false;
	}

	private void GatherPlayerSecondStats(BasePlayer player)
	{
	}

	private void LogNetworkUpdates()
	{
	}

	internal void OnPerformanceReportGenerated()
	{
		if (!Ready) return;
		if (!_firstReportGenerated)
		{
			_firstReportGenerated = true;
			return;
		}
		var current = Performance.current;

		if (current.frameID == _lastFrameID) return;
		_lastFrameID = current.frameID;

		var serverTag = Configuration.ServerTag;
		var epochNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();

		LogPerformanceReport(current, epochNow, serverTag);
	}

	private void LogPerformanceReport(Performance.Tick current, string epochNow, string serverTag)
	{
		_stringBuilder.Clear();

		_stringBuilder.Append("framerate,server=");
		_stringBuilder.Append(serverTag);
		_stringBuilder.Append(" instant=");
		_stringBuilder.Append(current.frameRate);
		_stringBuilder.Append(",average=");
		_stringBuilder.Append(current.frameRateAverage);
		_stringBuilder.Append(" ");
		_stringBuilder.Append(epochNow);

		_reportUploader.AddToSendBuffer(_stringBuilder.ToString());
	}


	#region Helpers

	public void UploadPacket<T>(string id, T data, Action<StringBuilder, T> serializer)
	{
		var serverTag = Configuration.ServerTag;
		var epochNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
		_stringBuilder.Clear();
		_stringBuilder.Append(id);
		_stringBuilder.Append(",server=");
		_stringBuilder.Append(serverTag);

		serializer.Invoke(_stringBuilder, data);

		_stringBuilder.Append(" ");
		_stringBuilder.Append(epochNow);

		AddToSendBuffer(_stringBuilder.ToString());
	}

	public void AddToSendBuffer(string toString) => _reportUploader.AddToSendBuffer(toString);

	private long GetMemoryUsage(Performance.Tick performanceTick)
	{
		if (performanceTick.memoryUsageSystem > 0)
			return performanceTick.memoryUsageSystem;

		_currentProcess ??= System.Diagnostics.Process.GetCurrentProcess();

		_currentProcess.Refresh();
		return _currentProcess.WorkingSet64 / 1024 / 1024;
	}

	private static void AppendPluginNameSanitized(StringBuilder builder, string name)
	{
		foreach (var c in name)
		{
			if (char.IsLetterOrDigit(c))
				builder.Append(c);
		}
	}

	private static void LogMethodInfo(StringBuilder builder, MethodInfo info)
	{
		builder.Append(",behaviour=\"");
		builder.Append(info.DeclaringType?.Name);
		builder.Append("\",method=\"");
		builder.Append(info.Name);
	}

	private static void LogMethodName(StringBuilder builder, string info)
	{
		builder.Append(",behaviour=\"");

		var start = 0;
		var dot = info.IndexOf('.');
		while (dot >= 0)
		{
			builder.Append(info, start, dot - start);
			builder.Append("\",method=\"");
			start = dot + 1;
			dot = info.IndexOf('.', start);
		}
		builder.Append(info, start, info.Length - start);
	}
	#endregion

	#region Commands

	private void RegisterCommands()
	{
		const string commandPrefix = "servermetrics";
		var reloadCfgCommand = new ConsoleSystem.Command()
		{
			Name = "reloadcfg",
			Parent = commandPrefix,
			FullName = commandPrefix + "." + "reloadcfg",
			ServerAdmin = true,
			Variable = false,
			Call = ReloadCfgCommand
		};

		var statusCommand = new ConsoleSystem.Command()
		{
			Name = "status",
			Parent = commandPrefix,
			FullName = commandPrefix + "." + "status",
			ServerAdmin = true,
			Variable = false,
			Call = StatusCommand
		};

		var reloadCfgCommandName = (Facepunch.StringView)(commandPrefix + "." + "reloadcfg");
		var statusCommandName = (Facepunch.StringView)(commandPrefix + "." + "status");

		ConsoleSystem.Index.Server.Dict[reloadCfgCommandName] = reloadCfgCommand;
		ConsoleSystem.Index.Server.Dict[statusCommandName] = statusCommand;

		// Would be nice if this had a public setter, or better yet, a register command helper
		// update: now it does
		ConsoleSystem.Index.All = ConsoleSystem.Index.All.Concat(new[] { reloadCfgCommand, statusCommand }).ToArray();
	}

	private void StatusCommand(ConsoleSystem.Arg arg)
	{
		_stringBuilder.Clear();
		_stringBuilder.AppendLine("[ServerMetrics]: Status");
		_stringBuilder.AppendLine("Overview");
		_stringBuilder.Append("\tReady: "); _stringBuilder.Append(Ready); _stringBuilder.AppendLine();
		_stringBuilder.AppendLine("Report Uploader:");
		_stringBuilder.Append("\tRunning: "); _stringBuilder.Append(_reportUploader.IsRunning); _stringBuilder.AppendLine();
		_stringBuilder.Append("\tIn Buffer: "); _stringBuilder.Append(_reportUploader.BufferSize); _stringBuilder.AppendLine();
		arg.ReplyWith(_stringBuilder.ToString());
	}

	private void ReloadCfgCommand(ConsoleSystem.Arg arg)
	{
		LoadConfiguration();
		if (!ValidateConfiguration() || Configuration.Enabled == false)
		{
			Ready = false;

			// why is there no cancel all invokes method ...
			var list = new List<InvokeAction>();
			InvokeHandler.FindInvokes(this, list);
			foreach (var invoke in list)
			{
				CancelInvoke(invoke.action);
			}

			foreach (var player in _playerStatsActions)
			{
				var basePlayer = BasePlayer.FindByID(player.Key);
				if (basePlayer == null) continue;
				basePlayer.CancelInvoke(player.Value);
			}
			_reportUploader.Stop();

			if (!Configuration.Enabled)
			{
				arg.ReplyWith("[ServerMetrics]: Metrics gathering has been disabled in the configuration");
				return;
			}
		}
		else if (!Ready)
		{
			Ready = true;
			StartLoggingMetrics();
		}
		arg.ReplyWith("[ServerMetrics]: Configuration reloaded");
	}

	#endregion

	#region Configuration

	private bool ValidateConfiguration()
	{
		if (Configuration == null) return false;

		var valid = true;
		if (Configuration.DatabaseUrl == ConfigData.DefaultInfluxDbUrl)
		{
			Debug.LogError("[ServerMetrics]: Default database url detected in configuration, loading aborted");
			valid = false;
		}

		if (Configuration.DatabaseName == ConfigData.DefaultInfluxDBName)
		{
			Debug.LogError("[ServerMetrics]: Default database name detected in configuration, loading aborted");
			valid = false;
		}

		if (Configuration.ServerTag == ConfigData.DefaultServerTag)
		{
			Debug.LogError("[ServerMetrics]: Default server tag detected in configuration, loading aborted");
			valid = false;
		}

		return valid;
	}

	private void LoadConfiguration()
	{
		try
		{
			var configStr = File.ReadAllText(ConfigurationPath);
			Configuration = JsonConvert.DeserializeObject<ConfigData>(configStr) ?? new ConfigData();
			var uri = new Uri(Configuration.DatabaseUrl);
			_baseUri = new Uri(uri, $"/write?db={Configuration.DatabaseName}&precision=ms&u={Configuration.DatabaseUser}&p={Configuration.DatabasePassword}");
		}
		catch
		{
			Debug.LogError("[ServerMetrics]: The configuration seems to be missing or malformed. Defaults will be loaded.");
			Configuration = new ConfigData();

			if (File.Exists(ConfigurationPath))
			{
				return;
			}
		}
		SaveConfiguration();
	}

	private void SaveConfiguration()
	{
		try
		{
			var configFileInfo = new FileInfo(ConfigurationPath);
			if (configFileInfo.Directory is { Exists: false })
			{
				configFileInfo.Directory.Create();
			}

			var serializedConfiguration = JsonConvert.SerializeObject(Configuration, Formatting.Indented);
			File.WriteAllText(ConfigurationPath, serializedConfiguration);
		}
		catch (Exception ex)
		{
			Debug.LogError("[ServerMetrics]: Failed to write configuration file");
			Debug.LogException(ex);
		}
	}

	#endregion
}
