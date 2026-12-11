// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// SPDX-License-Identifier: GPL-3.0-or-later

// C ABI over libdof. Drives libdof's Pinball directly instead of its DOF class, so the host chooses the global config
// path and can use the output gate, port tests and file confinement added by native/patches.

#include "vpe_dof.h"
#include "vpe_dof_text.h"
#include "vpe_dof_toys.h"

#include <algorithm>
#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <exception>
#include <map>
#include <memory>
#include <mutex>
#include <set>
#include <stdexcept>
#include <string>
#include <thread>
#include <typeinfo>
#include <unordered_map>
#include <vector>

#if defined(__GNUC__) || defined(__clang__)
#include <cxxabi.h>
#include <cstdlib>
#endif

#include "DOF/Config.h"
#include "DOF/DOF.h"
#include "Log.h"
#include "Pinball.h"
#include "cab/Cabinet.h"
#include "cab/out/IOutputController.h"
#include "cab/out/OutputControllerList.h"
#include "cab/out/OutputGate.h"
#include "cab/out/OutputList.h"
#include "cab/toys/IToy.h"
#include "cab/toys/ToyList.h"
#include "cab/toys/lwequivalent/LedWizEquivalent.h"
#include "general/FileInfo.h"
#include "general/FileReader.h"
#include "general/IOConfigurator.h"
#include "general/Path.h"
#include "general/PathConfinement.h"
#include "general/StringExtensions.h"
#include "globalconfiguration/GlobalConfig.h"
#include "ledcontrol/loader/LedControlConfig.h"
#include "ledcontrol/loader/LedControlConfigList.h"
#include "ledcontrol/loader/TableConfig.h"
#include "ledcontrol/loader/TableConfigList.h"

#include <tinyxml2/tinyxml2.h>

namespace
{

enum class State
{
	Created,
	Running,
	Finishing,
	Finished,
};

}

struct vpe_dof
{
	DOF::Pinball* pinball = nullptr;
	// The gate of the session this instance began, held until the instance is freed. The controllers' unit handles keep
	// it too, so an updater thread that still runs never reaches a freed gate.
	std::shared_ptr<DOF::OutputGate> gate;
	std::string basePath;
	// The host's routing of ini device ports (vpe_dof_set_output_map), applied when init sets up the cabinet.
	std::map<int32_t, std::vector<int32_t>> outputMaps;
	// Whether init was given a table or ROM, whose effects can use any layer of a toy (vpe_dof_test_toy).
	bool hasTable = false;
	std::atomic<State> state { State::Created };
	std::mutex lifecycle;
};

namespace
{

// Guards the single instance and the process-wide state of libdof.
std::mutex g_processLock;
vpe_dof* g_instance = nullptr;

// The host's log callback and its user pointer, swapped together. Replaced targets are never freed: a libdof thread
// may be delivering a line to one.
struct LogTarget
{
	vpe_dof_log_fn callback;
	void* user;
};
std::atomic<const LogTarget*> g_logTarget { nullptr };
// Lines being delivered, so vpe_dof_set_log can wait until none still uses the target it replaced.
std::atomic<int32_t> g_logCalls { 0 };
thread_local bool t_inLogCallback = false;
std::atomic<int32_t> g_logLevel { VPE_DOF_LOG_INFO };

// Lower is more severe. libdof's levels are not ordered by severity (INFO 0, WARN 1, ERROR 2, DEBUG 3).
int Severity(int32_t level)
{
	switch (level)
	{
	case VPE_DOF_LOG_ERROR: return 0;
	case VPE_DOF_LOG_WARN: return 1;
	case VPE_DOF_LOG_INFO: return 2;
	default: return 3;
	}
}

using vpe_dof_text::InitFailure;
using vpe_dof_text::WriteError;

void LIBDOFCALLBACK OnLibdofLog(DOF_LogLevel level, const char* format, va_list args);

// libdof buffers log lines in memory until its log is initialized. It never gets a log file here, so mark the log as
// initialized without one before anything logs. libdof's log callback and level are set once and for all to a
// trampoline that filters by severity, so libdof's unsynchronized logger fields are never written while it logs.
void QuietLogFile()
{
	static std::once_flag once;
	std::call_once(once, []() {
		DOF::Log::Init(false);
		DOF::Config* config = DOF::Config::GetInstance();
		config->SetLogLevel(DOF_LogLevel_DEBUG);
		config->SetLogCallback(&OnLibdofLog);
	});
}

void LIBDOFCALLBACK OnLibdofLog(DOF_LogLevel level, const char* format, va_list args)
{
	// counted before the target is read: a caller that replaces it and then sees no line in flight knows none has the old one
	g_logCalls.fetch_add(1, std::memory_order_seq_cst);
	struct Leave
	{
		~Leave() { g_logCalls.fetch_sub(1, std::memory_order_release); }
	} leave;
	const LogTarget* target = g_logTarget.load(std::memory_order_seq_cst);
	if (!target || !target->callback || !format)
		return;
	if (Severity(static_cast<int32_t>(level)) > Severity(g_logLevel.load(std::memory_order_relaxed)))
		return;
	vpe_dof_log_fn callback = target->callback;
	void* user = target->user;
	char stackBuffer[1024];
	va_list copy;
	va_copy(copy, args);
	int length = std::vsnprintf(stackBuffer, sizeof(stackBuffer), format, copy);
	va_end(copy);
	if (length < 0)
		return;
	t_inLogCallback = true;
	try
	{
		if (static_cast<size_t>(length) < sizeof(stackBuffer))
		{
			callback(static_cast<int32_t>(level), stackBuffer, user);
		}
		else
		{
			std::vector<char> heapBuffer(static_cast<size_t>(length) + 1);
			std::vsnprintf(heapBuffer.data(), heapBuffer.size(), format, args);
			callback(static_cast<int32_t>(level), heapBuffer.data(), user);
		}
	}
	catch (...)
	{
	}
	t_inLogCallback = false;
}

std::string GlobalConfigPath(const std::string& basePath) { return DOF::Path::Combine(basePath, "directoutputconfig", "GlobalConfig_B2SServer.xml"); }

// The global config of a base path, as a session loads it. Without the file, or if it cannot be read, a default one, or,
// if `required`, the error that fails a session's init (vpe_dof_init, Pinball::Setup). Confined by the caller.
DOF::GlobalConfig* LoadGlobalConfig(const std::string& basePath, bool required)
{
	std::string path = GlobalConfigPath(basePath);
	DOF::GlobalConfig* globalConfig = nullptr;
	bool exists = DOF::FileInfo(path).Exists();
	if (!exists && required)
		throw std::runtime_error("the configuration has no " + path);
	if (exists)
		globalConfig = DOF::GlobalConfig::GetGlobalConfigFromConfigXmlFile(DOF::FileInfo(path).FullName());
	if (!globalConfig && required)
		throw std::runtime_error("the global config " + path + " could not be loaded");
	if (!globalConfig)
		globalConfig = new DOF::GlobalConfig();
	globalConfig->SetGlobalConfigFilename(path);
	return globalConfig;
}

}

// Serializes hidapi's process-wide init and exit against device enumeration (vpe_dof_devices.cpp).
std::mutex& VpeDofHidLock()
{
	static std::mutex lock;
	return lock;
}

namespace
{

std::string Sanitize(std::string value)
{
	std::replace(value.begin(), value.end(), '|', '/');
	std::replace(value.begin(), value.end(), '\n', ' ');
	std::replace(value.begin(), value.end(), '\r', ' ');
	return value;
}

// The class name of a toy ("LedWizEquivalent"), from its dynamic type.
std::string TypeName(const DOF::IToy& toy)
{
	std::string name = typeid(toy).name();
#if defined(__GNUC__) || defined(__clang__)
	int status = 0;
	char* demangled = abi::__cxa_demangle(name.c_str(), nullptr, nullptr, &status);
	if (demangled)
	{
		if (status == 0)
			name = demangled;
		std::free(demangled);
	}
#endif
	for (const char* prefix : { "class ", "struct " })
	{
		if (name.rfind(prefix, 0) == 0)
			name = name.substr(std::char_traits<char>::length(prefix));
	}
	size_t ns = name.rfind("::");
	return ns == std::string::npos ? name : name.substr(ns + 2);
}

bool IsRunning(vpe_dof* dof) { return dof && dof->state.load(std::memory_order_acquire) == State::Running; }

// Called with dof->lifecycle held. `error`, if given, gets why finishing failed, if that text can be made: the instance
// is finished and the status reported whatever memory is left.
int32_t FinishLocked(vpe_dof* dof, std::string* error)
{
	State state = dof->state.load();
	if (state == State::Finished)
		return VPE_DOF_OK;
	if (state == State::Created)
	{
		dof->state = State::Finished;
		return VPE_DOF_OK;
	}
	dof->state = State::Finishing;
	int32_t status = VPE_DOF_OK;
	try
	{
		dof->pinball->Finish();
	}
	catch (const std::exception& e)
	{
		status = VPE_DOF_ERROR;
		try
		{
			if (error)
				*error = e.what();
		}
		catch (...)
		{
		}
	}
	catch (...)
	{
		status = VPE_DOF_ERROR;
	}
	try
	{
		DOF::Log::Finish();
		DOF::Log::Init(false);
	}
	catch (...)
	{
	}
	dof->state = State::Finished;
	return status;
}

// Routes the ports of the LedWiz equivalents as the host mapped them (vpe_dof_set_output_map), by the output names the
// cabinet gave them: the table config copies those names into its toys, and a port test resolves them through the
// equivalent. Each port takes the name its target had before any was changed, so ports can trade places.
void ApplyOutputMaps(const std::map<int32_t, std::vector<int32_t>>& maps, DOF::Cabinet* cabinet)
{
	DOF::ToyList* toys = cabinet ? cabinet->GetToys() : nullptr;
	if (maps.empty() || !toys)
		return;
	for (DOF::IToy* toy : *toys)
	{
		auto* lwe = dynamic_cast<DOF::LedWizEquivalent*>(toy);
		if (!lwe)
			continue;
		auto map = maps.find(lwe->GetLedWizNumber());
		if (map == maps.end())
			continue;
		DOF::LedWizEquivalentOutputList& outputs = lwe->GetOutputs();
		std::unordered_map<int, std::string> names;
		for (DOF::LedWizEquivalentOutput* output : outputs)
		{
			// The first of a number, which is the one libdof's lookup finds.
			if (output)
				names.emplace(output->GetLedWizEquivalentOutputNumber(), output->GetOutputName());
		}
		int routed = 0;
		for (size_t i = 0; i < map->second.size(); i++)
		{
			const int port = static_cast<int>(i) + 1;
			const int target = map->second[i];
			if (target == 0 || target == port)
				continue;
			// a negative target drives nothing: the port loses its output's name
			auto name = target > 0 ? names.find(target) : names.end();
			const std::string targetName = name != names.end() ? name->second : std::string();
			if (DOF::LedWizEquivalentOutput* output = outputs.FindByNumber(port))
				output->SetOutputName(targetName);
			else if (!targetName.empty())
				outputs.AddOutput(new DOF::LedWizEquivalentOutput(port, targetName));
			routed++;
		}
		DOF::Log::Write("VPE: routed " + std::to_string(routed) + " port(s) of LedWiz equivalent " + std::to_string(lwe->GetLedWizNumber())
			+ " as the player's output wiring says");
	}
}

}

extern "C" {

VPE_DOF_API int32_t VPE_DOF_CALL vpe_dof_abi_version(void) { return VPE_DOF_ABI_VERSION; }

VPE_DOF_API const char* VPE_DOF_CALL vpe_dof_libdof_version(void) { return LIBDOF_VERSION; }

VPE_DOF_API void VPE_DOF_CALL vpe_dof_set_log(vpe_dof_log_fn callback, void* user, int32_t level)
{
	try
	{
		QuietLogFile();
		g_logLevel.store(std::clamp<int32_t>(level, VPE_DOF_LOG_INFO, VPE_DOF_LOG_DEBUG), std::memory_order_relaxed);
		g_logTarget.store(callback ? new LogTarget { callback, user } : nullptr, std::memory_order_seq_cst);
		// Lines that read the previous target finish before this returns, so the caller can unload what it pointed to: a
		// line counts itself before it reads the target, so once the count is zero after the store, every later line reads
		// the new one. Without a deadline, since one would let a stalled line call into what was unloaded; the callback
		// must not block. Not from inside a callback, which would wait for itself.
		if (!t_inLogCallback)
		{
			while (g_logCalls.load(std::memory_order_seq_cst) != 0)
				std::this_thread::yield();
		}
	}
	catch (...)
	{
	}
}

VPE_DOF_API vpe_dof* VPE_DOF_CALL vpe_dof_create(const char* base_path, int32_t* status)
{
	auto setStatus = [status](int32_t value) {
		if (status)
			*status = value;
	};
	if (!base_path || !*base_path)
	{
		setStatus(VPE_DOF_INVALID_ARGUMENT);
		return nullptr;
	}
	vpe_dof* dof = nullptr;
	bool ioInitialized = false;
	try
	{
		std::lock_guard<std::mutex> lock(g_processLock);
		if (g_instance)
		{
			setStatus(VPE_DOF_BUSY);
			return nullptr;
		}
		try
		{
			QuietLogFile();
			dof = new vpe_dof();
			dof->basePath = base_path;
			DOF::Config::GetInstance()->SetBasePath(base_path);
			DOF::PathConfinement::SetRoot(base_path);
			// A configuration that cannot be used fails init instead of falling back to defaults or auto-configuring
			// whatever hardware is connected. An output controller that cannot be read is skipped (the patch), and the
			// importer reports it beforehand (vpe_dof_cabinet_controllers).
			DOF::Config::GetInstance()->SetStrictSetup(true);
			dof->gate = DOF::OutputGate::BeginSession().shared_from_this();
			{
				std::lock_guard<std::mutex> hid(VpeDofHidLock());
				DOF::IOConfigurator::Initialize();
			}
			ioInitialized = true;
			dof->pinball = new DOF::Pinball();
		}
		catch (...)
		{
			if (dof)
			{
				delete dof->pinball;
				delete dof;
			}
			if (ioInitialized)
			{
				try
				{
					std::lock_guard<std::mutex> hid(VpeDofHidLock());
					DOF::IOConfigurator::Shutdown();
				}
				catch (...)
				{
				}
			}
			setStatus(VPE_DOF_ERROR);
			return nullptr;
		}
		g_instance = dof;
		setStatus(VPE_DOF_OK);
		return dof;
	}
	catch (...)
	{
		setStatus(VPE_DOF_ERROR);
		return nullptr;
	}
}

VPE_DOF_API int32_t VPE_DOF_CALL vpe_dof_init(vpe_dof* dof, const char* table_file, const char* rom_name, char* error, int32_t error_size)
{
	if (!dof)
		return VPE_DOF_INVALID_ARGUMENT;
	try
	{
		std::lock_guard<std::mutex> lock(dof->lifecycle);
		if (dof->state.load() != State::Created)
		{
			WriteError(error, error_size, "init was already called");
			return VPE_DOF_INVALID_STATE;
		}
		std::exception_ptr failure;
		try
		{
			// Without its global config libdof would fall back to defaults and auto-configure the cabinet from whatever
			// hardware is connected. The host always writes one, so a missing file is an error.
			const std::string globalConfig = GlobalConfigPath(dof->basePath);
			if (!DOF::FileInfo(globalConfig).Exists())
			{
				WriteError(error, error_size, ("the configuration has no " + globalConfig).c_str());
				dof->state = State::Finished;
				return VPE_DOF_ERROR;
			}
			// Before the table config makes its toys from the cabinet's outputs, and only once the cabinet is set up.
			const auto maps = dof->outputMaps;
			dof->hasTable = (table_file && *table_file) || (rom_name && *rom_name);
			const bool hasTable = dof->hasTable;
			dof->pinball->SetCabinetReady([maps, hasTable](DOF::Cabinet* cabinet) {
				ApplyOutputMaps(maps, cabinet);
				// Without a table (hardware test session), leave cabinet toys idle unless a toy test lights them:
				// otherwise a toy with an inverted or nonzero-idle curve would drive unrelated outputs when the gate opens.
				if (!hasTable && cabinet && cabinet->GetToys())
					cabinet->GetToys()->SetSkipEmptyLayerToys(true);
			});
			dof->pinball->Setup(globalConfig, table_file ? table_file : "", rom_name ? rom_name : "");
			dof->pinball->Init();
			dof->state = State::Running;
			return VPE_DOF_OK;
		}
		catch (...)
		{
			// Kept without making any text: that could fail for lack of memory, and so skip what follows.
			failure = std::current_exception();
		}
		// Init may have started controller threads, or a controller may have taken its connect test, before it failed: stop
		// what was started first. What could not be turned off then is part of the error, ahead of it (InitFailure).
		dof->state = State::Running;
		std::string finishError;
		bool stopped = FinishLocked(dof, &finishError) == VPE_DOF_OK;
		try
		{
			std::string message = "libdof failed to initialize";
			try
			{
				if (failure)
					std::rethrow_exception(failure);
			}
			catch (const std::exception& e)
			{
				message = e.what();
			}
			catch (...)
			{
			}
			if (!stopped && finishError.empty())
				finishError = "libdof failed to finish";
			WriteError(error, error_size, InitFailure(message, stopped ? std::string() : finishError).c_str());
		}
		catch (...)
		{
			WriteError(error, error_size, stopped ? "init failed" : "init failed, and stopping what it started failed too; outputs may still be on");
		}
		return VPE_DOF_ERROR;
	}
	catch (...)
	{
		WriteError(error, error_size, "libdof failed to initialize");
		return VPE_DOF_ERROR;
	}
}

VPE_DOF_API void VPE_DOF_CALL vpe_dof_data(vpe_dof* dof, char type, int32_t number, int32_t value)
{
	if (!IsRunning(dof))
		return;
	try
	{
		dof->pinball->ReceiveData(type, number, value);
	}
	catch (...)
	{
	}
}

VPE_DOF_API void VPE_DOF_CALL vpe_dof_data_named(vpe_dof* dof, const char* name, int32_t value)
{
	if (!IsRunning(dof) || !name)
		return;
	try
	{
		dof->pinball->ReceiveData(std::string(name), value);
	}
	catch (...)
	{
	}
}

VPE_DOF_API int32_t VPE_DOF_CALL vpe_dof_pending_input(vpe_dof* dof)
{
	if (!IsRunning(dof))
		return 0;
	try
	{
		return dof->pinball->GetPendingInputCount();
	}
	catch (...)
	{
		return 0;
	}
}

VPE_DOF_API int32_t VPE_DOF_CALL vpe_dof_finish(vpe_dof* dof, char* error, int32_t error_size)
{
	if (!dof)
		return VPE_DOF_INVALID_ARGUMENT;
	try
	{
		std::lock_guard<std::mutex> lock(dof->lifecycle);
		std::string message;
		int32_t status = FinishLocked(dof, &message);
		if (status != VPE_DOF_OK)
			WriteError(error, error_size, message.empty() ? "libdof failed to finish" : message.c_str());
		return status;
	}
	catch (...)
	{
		WriteError(error, error_size, "libdof failed to finish");
		return VPE_DOF_ERROR;
	}
}

VPE_DOF_API void VPE_DOF_CALL vpe_dof_destroy(vpe_dof* dof)
{
	if (!dof)
		return;
	try
	{
		{
			std::lock_guard<std::mutex> lock(dof->lifecycle);
			FinishLocked(dof, nullptr);
		}
		std::lock_guard<std::mutex> lock(g_processLock);
		try
		{
			delete dof->pinball;
		}
		catch (...)
		{
		}
		dof->pinball = nullptr;
		try
		{
			std::lock_guard<std::mutex> hid(VpeDofHidLock());
			DOF::IOConfigurator::Shutdown();
		}
		catch (...)
		{
		}
		if (g_instance == dof)
			g_instance = nullptr;
		delete dof;
	}
	catch (...)
	{
	}
}

VPE_DOF_API int64_t VPE_DOF_CALL vpe_dof_set_output_gate(vpe_dof* dof, int32_t open)
{
	if (!dof)
		return -1;
	try
	{
		State state = dof->state.load();
		if (state == State::Running)
			return dof->pinball->SetOutputGate(open != 0);
		// Once finish started, DOF's main thread takes no change: a closing latches the gate, which the controllers send
		// without it and the final blackout confirms, and an opening is refused.
		if (state == State::Finishing)
			return open ? -1 : dof->gate->Latch();
		// Never waits for a running init or finish.
		std::unique_lock<std::mutex> lock(dof->lifecycle, std::try_to_lock);
		if (!lock.owns_lock() || dof->state.load() != State::Created)
			return -1;
		// No outputs exist yet: the state applies to everything init creates.
		DOF::OutputGate& gate = *dof->gate;
		int64_t generation = gate.Request(open != 0);
		gate.Apply(open != 0);
		gate.Publish(generation);
		return generation;
	}
	catch (...)
	{
		return -1;
	}
}

VPE_DOF_API int32_t VPE_DOF_CALL vpe_dof_set_connect_tests(vpe_dof* dof, int32_t allowed)
{
	if (!dof)
		return VPE_DOF_INVALID_ARGUMENT;
	try
	{
		// The session that create began allows them, so this lasts for the instance.
		dof->gate->SetConnectTests(allowed != 0);
		return VPE_DOF_OK;
	}
	catch (...)
	{
		return VPE_DOF_ERROR;
	}
}

VPE_DOF_API int64_t VPE_DOF_CALL vpe_dof_latch_output_gate(vpe_dof* dof)
{
	if (!dof)
		return -1;
	try
	{
		// Latches the instance's session at once in every state, without DOF's main thread: the controllers' updaters send
		// the closing. Init keeps it (the session began at create), and finish turns everything off anyway. A later
		// instance has a session of its own, which this never reaches.
		return dof->gate->Latch();
	}
	catch (...)
	{
		return -1;
	}
}

VPE_DOF_API int32_t VPE_DOF_CALL vpe_dof_gate_state(vpe_dof* dof, int64_t generation, int32_t* confirmed, int32_t* pending, int32_t* failed, int32_t* untouched)
{
	if (confirmed)
		*confirmed = 0;
	if (pending)
		*pending = 0;
	if (failed)
		*failed = 0;
	if (untouched)
		*untouched = 0;
	if (!dof || generation < 0)
		return 0;
	try
	{
		DOF::OutputGate& gate = *dof->gate;
		DOF::OutputGate::Counts counts;
		DOF::OutputGate::Status status = gate.GetState(generation, counts);
		if (confirmed)
			*confirmed = counts.confirmed;
		if (pending)
			*pending = counts.pending;
		if (failed)
			*failed = counts.failed;
		if (untouched)
			*untouched = counts.untouched;
		switch (status)
		{
		case DOF::OutputGate::Status::Applied: return 1;
		case DOF::OutputGate::Status::Superseded: return 2;
		default: return 0;
		}
	}
	catch (...)
	{
		return 0;
	}
}

VPE_DOF_API int32_t VPE_DOF_CALL vpe_dof_gate_pending(vpe_dof* dof, int64_t generation, vpe_dof_string_fn callback, void* user)
{
	if (!dof || !callback || generation < 0)
		return VPE_DOF_INVALID_ARGUMENT;
	try
	{
		for (const std::string& name : dof->gate->GetPending(generation))
			callback(Sanitize(name).c_str(), user);
		return VPE_DOF_OK;
	}
	catch (...)
	{
		return VPE_DOF_ERROR;
	}
}

VPE_DOF_API int32_t VPE_DOF_CALL vpe_dof_test_output(vpe_dof* dof, int32_t device, int32_t port, int32_t value)
{
	if (!IsRunning(dof))
		return VPE_DOF_INVALID_STATE;
	// as vpe_dof_describe: a cabinet entry without a number has port 0, which is no port
	if (port < 1)
		return VPE_DOF_INVALID_ARGUMENT;
	try
	{
		DOF::Cabinet* cabinet = dof->pinball->GetCabinet();
		DOF::ToyList* toys = cabinet ? cabinet->GetToys() : nullptr;
		if (!toys)
			return VPE_DOF_INVALID_ARGUMENT;
		// The cabinet's toys and their outputs are fixed after init, so the lookup can run on this thread.
		DOF::IOutput* output = nullptr;
		for (DOF::IToy* toy : *toys)
		{
			auto* lwe = dynamic_cast<DOF::LedWizEquivalent*>(toy);
			if (lwe && lwe->GetLedWizNumber() == device)
			{
				output = lwe->GetOutput(port);
				break;
			}
		}
		if (!output)
			return VPE_DOF_INVALID_ARGUMENT;
		return dof->pinball->Post([output, value]() {
			if (value < 0)
				output->ClearTestOverride();
			else
				output->SetTestOverride(static_cast<uint8_t>(std::min<int32_t>(value, 255)));
		}) ? VPE_DOF_OK : VPE_DOF_INVALID_STATE;
	}
	catch (...)
	{
		return VPE_DOF_ERROR;
	}
}

VPE_DOF_API int32_t VPE_DOF_CALL vpe_dof_test_toy(vpe_dof* dof, int32_t device, int32_t port, int32_t value, char* toy, int32_t toy_size)
{
	WriteError(toy, toy_size, "");
	// Only without a table: an effect could use the test's layer, which clearing would wipe. Set before the state
	// changed to running, so it is read after that.
	if (!IsRunning(dof) || dof->hasTable)
		return VPE_DOF_INVALID_STATE;
	// as vpe_dof_describe: a cabinet entry without a number has port 0, which is no port
	if (port < 1)
		return VPE_DOF_INVALID_ARGUMENT;
	try
	{
		DOF::Cabinet* cabinet = dof->pinball->GetCabinet();
		DOF::ToyList* toys = cabinet ? cabinet->GetToys() : nullptr;
		if (!toys)
			return VPE_DOF_INVALID_ARGUMENT;
		// The toy vpe_dof_describe reports as 't': on the first equivalent of the number, the first output of the port, and
		// the first toy of its name. The cabinet's toys and their outputs are fixed after init.
		const DOF::LedWizEquivalentOutput* output = nullptr;
		for (DOF::IToy* other : *toys)
		{
			auto* lwe = dynamic_cast<DOF::LedWizEquivalent*>(other);
			if (lwe && lwe->GetLedWizNumber() == device)
			{
				output = lwe->GetOutputs().FindByNumber(port);
				break;
			}
		}
		// a port that drives a controller output is set with vpe_dof_test_output
		if (!output || output->GetOutput() || output->GetOutputName().empty())
			return VPE_DOF_INVALID_ARGUMENT;
		DOF::IToy* target = toys->FindByName(output->GetOutputName());
		if (!target)
			return VPE_DOF_INVALID_ARGUMENT;
		WriteError(toy, toy_size, (Sanitize(TypeName(*target)) + "|" + Sanitize(target->GetName())).c_str());
		if (vpe_dof_toys::KindOf(target) == vpe_dof_toys::Kind::None)
			return VPE_DOF_NOT_SUPPORTED;
		const int v = std::clamp<int32_t>(value, 0, 255);
		return dof->pinball->Post([target, v]() { vpe_dof_toys::Light(target, v); }) ? VPE_DOF_OK : VPE_DOF_INVALID_STATE;
	}
	catch (...)
	{
		return VPE_DOF_ERROR;
	}
}

VPE_DOF_API int32_t VPE_DOF_CALL vpe_dof_test_pixels(vpe_dof* dof, const char* toy_name, const uint8_t* rgb, int32_t count)
{
	// as vpe_dof_test_toy: only without a table, whose effects could use the test's layer
	if (!IsRunning(dof) || dof->hasTable)
		return VPE_DOF_INVALID_STATE;
	if (!toy_name || !*toy_name || count < 0 || (count > 0 && !rgb))
		return VPE_DOF_INVALID_ARGUMENT;
	try
	{
		DOF::Cabinet* cabinet = dof->pinball->GetCabinet();
		DOF::ToyList* toys = cabinet ? cabinet->GetToys() : nullptr;
		// the cabinet's toys and their size are fixed after init
		DOF::IToy* target = toys ? toys->FindByName(toy_name) : nullptr;
		if (!target)
			return VPE_DOF_INVALID_ARGUMENT;
		auto* matrix = dynamic_cast<DOF::IMatrixToy<DOF::RGBAColor>*>(target);
		if (!matrix)
			return VPE_DOF_NOT_SUPPORTED;
		if (static_cast<int64_t>(count) > static_cast<int64_t>(matrix->GetWidth()) * matrix->GetHeight())
			return VPE_DOF_INVALID_ARGUMENT;
		std::vector<uint8_t> colours(rgb, rgb + static_cast<size_t>(count) * 3);
		return dof->pinball->Post([target, colours = std::move(colours)]() { vpe_dof_toys::SetPixels(target, colours); }) ? VPE_DOF_OK : VPE_DOF_INVALID_STATE;
	}
	catch (...)
	{
		return VPE_DOF_ERROR;
	}
}

VPE_DOF_API int32_t VPE_DOF_CALL vpe_dof_set_output_map(vpe_dof* dof, int32_t device, const int32_t* targets, int32_t count)
{
	if (!dof || device < 1 || device > 999 || count < 0 || count > 4096 || (count > 0 && !targets))
		return VPE_DOF_INVALID_ARGUMENT;
	try
	{
		std::lock_guard<std::mutex> lock(dof->lifecycle);
		if (dof->state.load() != State::Created)
			return VPE_DOF_INVALID_STATE;
		if (count == 0)
			dof->outputMaps.erase(device);
		else
			dof->outputMaps[device] = std::vector<int32_t>(targets, targets + count);
		return VPE_DOF_OK;
	}
	catch (...)
	{
		return VPE_DOF_ERROR;
	}
}

VPE_DOF_API int32_t VPE_DOF_CALL vpe_dof_describe(vpe_dof* dof, vpe_dof_string_fn callback, void* user)
{
	if (!dof || !callback)
		return VPE_DOF_INVALID_ARGUMENT;
	if (!IsRunning(dof))
		return VPE_DOF_INVALID_STATE;
	try
	{
		DOF::Cabinet* cabinet = dof->pinball->GetCabinet();
		if (!cabinet)
			return VPE_DOF_INVALID_STATE;
		if (DOF::OutputControllerList* controllers = cabinet->GetOutputControllers())
		{
			for (DOF::IOutputController* controller : *controllers)
			{
				if (!controller)
					continue;
				const DOF::OutputList* outputs = controller->GetOutputs();
				std::string line = "controller|" + Sanitize(controller->GetXmlElementName()) + "|" + Sanitize(controller->GetName()) + "|"
					+ std::to_string(outputs ? outputs->size() : 0);
				callback(line.c_str(), user);
			}
		}
		if (DOF::ToyList* toys = cabinet->GetToys())
		{
			for (DOF::IToy* toy : *toys)
			{
				if (!toy)
					continue;
				std::string line = "toy|" + Sanitize(TypeName(*toy)) + "|" + Sanitize(toy->GetName());
				callback(line.c_str(), user);
			}
			// What vpe_dof_test_output finds on each device: the first equivalent of a number, and the first output of a port
			std::set<int> described;
			for (DOF::IToy* toy : *toys)
			{
				auto* lwe = dynamic_cast<DOF::LedWizEquivalent*>(toy);
				if (!lwe || !described.insert(lwe->GetLedWizNumber()).second)
					continue;
				std::string ports;
				std::vector<bool> seen;
				bool more = false;
				for (const DOF::LedWizEquivalentOutput* output : lwe->GetOutputs())
				{
					const int number = output ? output->GetLedWizEquivalentOutputNumber() : 0;
					more |= number > 4096;
					if (number < 1 || number > 4096)
						continue;
					if (static_cast<int>(ports.size()) < number)
					{
						ports.resize(number, '-');
						seen.resize(number, false);
					}
					if (seen[number - 1])
						continue;
					seen[number - 1] = true;
					char kind = '-';
					if (output->GetOutput())
						kind = 'o';
					else if (!output->GetOutputName().empty())
					{
						for (DOF::IToy* other : *toys)
						{
							if (other && other->GetName() == output->GetOutputName())
							{
								kind = 't';
								break;
							}
						}
					}
					ports[number - 1] = kind;
				}
				// a '+' after the ports: the device has ports beyond them
				std::string line = "device|" + std::to_string(lwe->GetLedWizNumber()) + "|" + ports + (more ? "+" : "");
				callback(line.c_str(), user);
			}
		}
		return VPE_DOF_OK;
	}
	catch (...)
	{
		return VPE_DOF_ERROR;
	}
}

VPE_DOF_API int32_t VPE_DOF_CALL vpe_dof_rom_names(const char* base_path, const char* table_file, vpe_dof_string_fn callback, void* user)
{
	if (!base_path || !*base_path || !callback)
		return -1;
	DOF::GlobalConfig* globalConfig = nullptr;
	DOF::LedControlConfigList* configs = nullptr;
	try
	{
		QuietLogFile();
		DOF::PathConfinement::ThreadRoot confinement(base_path);
		globalConfig = LoadGlobalConfig(base_path, false);

		std::unordered_map<int, DOF::FileInfo> iniFiles = globalConfig->GetIniFilesDictionary(table_file ? table_file : "");
		configs = new DOF::LedControlConfigList();
		if (!iniFiles.empty())
			configs->LoadLedControlFiles(iniFiles, false);

		int32_t count = 0;
		for (DOF::LedControlConfig* config : *configs)
		{
			DOF::TableConfigList* tables = config ? config->GetTableConfigurations() : nullptr;
			if (!tables)
				continue;
			for (size_t i = 0; i < tables->Size(); i++)
			{
				std::string line = std::to_string(config->GetLedWizNumber()) + "|" + Sanitize((*tables)[i]->GetShortRomName());
				callback(line.c_str(), user);
				count++;
			}
		}
		delete configs;
		delete globalConfig;
		return count;
	}
	catch (...)
	{
		delete configs;
		delete globalConfig;
		return -1;
	}
}

VPE_DOF_API int32_t VPE_DOF_CALL vpe_dof_cabinet_controllers(const char* base_path, vpe_dof_controller_fn callback, void* user, char* error, int32_t error_size)
{
	WriteError(error, error_size, "");
	if (!base_path || !*base_path || !callback)
	{
		WriteError(error, error_size, "no base path or callback");
		return -1;
	}
	DOF::GlobalConfig* globalConfig = nullptr;
	DOF::FileInfo* cabinetFile = nullptr;
	try
	{
		QuietLogFile();
		// Sessions run in strict setup (vpe_dof_create), which decides how some controllers read their settings.
		DOF::Config::GetInstance()->SetStrictSetup(true);
		DOF::PathConfinement::ThreadRoot confinement(base_path);
		// A global config that is missing or cannot be read fails a session's init, so it fails the check too.
		globalConfig = LoadGlobalConfig(base_path, true);
		cabinetFile = globalConfig->GetCabinetConfigFile();
		int32_t count = 0;
		// A pattern no file matches fails a session's init (strict setup), as a missing file does. Without a pattern there
		// are no controllers to read: a session auto-configures, which VPE never asks for.
		const std::string& pattern = globalConfig->GetCabinetConfigFilePattern().GetPattern();
		if (!cabinetFile && !DOF::StringExtensions::IsNullOrWhiteSpace(pattern))
			throw std::runtime_error("the cabinet config " + pattern + " does not exist");
		if (cabinetFile)
		{
			std::string name = cabinetFile->FullName();
			if (!cabinetFile->Exists())
				throw std::runtime_error("the cabinet config " + name + " does not exist");
			// Read as a session reads it (Cabinet::GetCabinetFromConfigXml), and each controller with the loader the session
			// uses, which neither opens a device nor touches what a running session uses (OutputControllerList::Check).
			std::string xml = DOF::FileReader::ReadFileToString(name);
			tinyxml2::XMLDocument doc;
			if (xml.empty() || doc.Parse(xml.c_str()) != tinyxml2::XML_SUCCESS)
				throw std::runtime_error("the cabinet config " + name + " is not valid XML" + (xml.empty() ? std::string() : std::string(": ") + doc.ErrorStr()));
			const tinyxml2::XMLElement* root = doc.FirstChildElement("Cabinet");
			if (!root)
				throw std::runtime_error("the cabinet config " + name + " has no Cabinet element");
			for (const DOF::OutputControllerList::ControllerCheck& check : DOF::OutputControllerList::Check(root->FirstChildElement("OutputControllers")))
			{
				callback(check.loaded ? 1 : 0, check.type.c_str(), check.name.c_str(), check.reason.c_str(), user);
				count++;
			}
		}
		delete cabinetFile;
		delete globalConfig;
		return count;
	}
	catch (const std::exception& e)
	{
		WriteError(error, error_size, e.what());
	}
	catch (...)
	{
		WriteError(error, error_size, "libdof could not read the cabinet config");
	}
	delete cabinetFile;
	delete globalConfig;
	return -1;
}

}
