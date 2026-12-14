#pragma once

#include "process_identity.hpp"
#include "details_worker/protocol.hpp"
#include <memory>
#include <optional>

namespace nks {

struct ProcessDetailsRequest {
    ProcessIdentity target;
    details::Command command{};
    std::uint64_t moduleBase{};
    std::uint64_t handleValue{};
    std::wstring modulePath;
    /// Files of a restartManager request or targets of a fileUsers request.
    std::vector<std::wstring> paths;
    details::FileUsersRequest fileUsers;
};

struct ProcessModuleDetail {
    std::uint64_t base{}, imageSize{};
    std::wstring name, path;
};

struct ProcessFileSignature {
    details::SignatureState state{details::SignatureState::unavailable};
    details::SignatureSource source{details::SignatureSource::none};
    LONG trustCode{};
    std::wstring path, publisher;
};

struct ProcessHandleDetail {
    details::HandleInfo info;
    std::wstring type, name;
};

struct ProcessOwnerDetail {
    ProcessIdentity identity;
    std::wstring name;
    std::uint64_t created100ns{};
};

/// A process the Restart Manager reports for the registered files. The identity stays missing when the process
/// could not be tied to a running one with the same start time.
struct RestartManagerDetail {
    ProcessIdentity identity;
    std::uint64_t started100ns{};
    std::uint32_t applicationType{}, status{}, session{};
    bool restartable{};
    std::wstring name, application, service;
};

struct ProcessApplicationDetail {
    ProcessIdentity owner, host;
    std::uint64_t window{};
    std::wstring title, appId, package;
    SampleState appIdState{SampleState::unavailable}, packageState{SampleState::unavailable};
};

struct ProcessDetailsResult {
    details::ResultState state{details::ResultState::unavailable};
    DWORD win32Error{};
    LONG ntStatus{};
    details::Architecture architecture{};
    std::uint32_t flags{};
    std::vector<details::Thread> threads;
    std::vector<ProcessModuleDetail> modules;
    std::optional<ProcessFileSignature> signature;
    std::vector<details::MemoryRegion> memory;
    std::vector<details::HandleEntry> handles;
    std::optional<ProcessHandleDetail> handleInfo;
    std::vector<ProcessOwnerDetail> owners;
    /// Processes left out of owners because their identity could not be verified. The idle process (PID 0) is left out
    /// too but not counted: it never has an identity and holds no handles.
    std::uint32_t ownersUnverified{};
    std::vector<ProcessApplicationDetail> applications;
    std::vector<RestartManagerDetail> restartManager;
};

struct DetailHandleCloser {
    void operator()(HANDLE handle) const noexcept { if (handle && handle != INVALID_HANDLE_VALUE) CloseHandle(handle); }
};
using DetailHandle = std::unique_ptr<void, DetailHandleCloser>;

ProcessDetailsResult readProcessDetails(const ProcessDetailsRequest& request);
void readFileSignatureOnDisk(const std::wstring& path, ProcessDetailsResult& result);
void readProcessMemory(HANDLE process, ProcessDetailsResult& result);
void readProcessHandles(HANDLE process, ProcessDetailsResult& result);
void readProcessHandleInfo(HANDLE process, std::uint64_t value, ProcessDetailsResult& result);
LONG queryObjectText(HANDLE object, bool name, std::wstring& text);
// Reads the fingerprint of the object that `pinned` refers to through a same-access copy of `value`; false when unavailable.
bool readHandleFingerprint(HANDLE process, std::uint64_t value, HANDLE pinned, const std::wstring& type, details::HandleFingerprint& fingerprint);
void readProcessOwners(const ProcessDetailsRequest& request, ProcessDetailsResult& result);
void readProcessApplications(const ProcessDetailsRequest& request, ProcessDetailsResult& result);
void readRestartManager(const ProcessDetailsRequest& request, ProcessDetailsResult& result);

}
