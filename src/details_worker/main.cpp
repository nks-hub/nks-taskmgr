#include "protocol.hpp"
#include "core/helper_policy.hpp"
#include "collectors/file_users.hpp"
#include "collectors/process_details.hpp"
#include <windows.h>
#include <cstring>
#include <limits>
#include <new>
#include <stdexcept>
#include <string_view>
#include <type_traits>
#include <vector>

namespace {

bool readAll(HANDLE pipe, void* destination, DWORD size, bool* ended = nullptr)
{
    auto* bytes = static_cast<std::byte*>(destination);
    const auto initialSize = size;
    while (size) {
        DWORD received{};
        if (!ReadFile(pipe, bytes, size, &received, nullptr)) {
            const auto error = GetLastError();
            if (ended && size == initialSize && (error == ERROR_BROKEN_PIPE || error == ERROR_HANDLE_EOF)) *ended = true;
            return false;
        }
        if (!received) { if (ended && size == initialSize) *ended = true; return false; }
        bytes += received; size -= received;
    }
    return true;
}

bool writeAll(HANDLE pipe, const void* source, DWORD size)
{
    const auto* bytes = static_cast<const std::byte*>(source);
    while (size) {
        DWORD written{};
        if (!WriteFile(pipe, bytes, size, &written, nullptr) || !written) return false;
        bytes += written; size -= written;
    }
    return true;
}

bool validText(std::wstring_view text)
{
    if (text.size() > nks::details::maximumStringChars) return false;
    for (std::size_t i = 0; i < text.size(); ++i) {
        const auto unit = static_cast<std::uint16_t>(text[i]);
        if (!unit) return false;
        if (unit >= 0xd800 && unit <= 0xdbff) {
            if (++i == text.size() || text[i] < 0xdc00 || text[i] > 0xdfff) return false;
        } else if (unit >= 0xdc00 && unit <= 0xdfff) return false;
    }
    return true;
}

bool signatureCommand(nks::details::Command command)
{
    return command == nks::details::Command::signature || command == nks::details::Command::fileSignature;
}

bool pathList(nks::details::Command command)
{
    return command == nks::details::Command::restartManager || command == nks::details::Command::fileUsers;
}

/// Reads count paths, each a character count followed by its UTF-16 text, that fill the payload from offset to its end.
bool readPaths(const std::vector<std::byte>& payload, std::size_t offset, std::uint32_t count, std::vector<std::wstring>& paths)
{
    paths.reserve(count);
    for (std::uint32_t i = 0; i < count; ++i) {
        std::uint32_t chars{};
        if (payload.size() - offset < sizeof(chars)) return false;
        std::memcpy(&chars, payload.data() + offset, sizeof(chars)); offset += sizeof(chars);
        if (!chars || chars > nks::details::maximumStringChars || (payload.size() - offset) / sizeof(wchar_t) < chars) return false;
        std::wstring path(chars, L'\0');
        std::memcpy(path.data(), payload.data() + offset, chars * sizeof(wchar_t)); offset += chars * sizeof(wchar_t);
        if (!validText(path)) return false;
        paths.push_back(std::move(path));
    }
    return offset == payload.size();
}

bool requestData(const nks::details::Request& header, const std::vector<std::byte>& payload, nks::ProcessDetailsRequest& request)
{
    if (header.reserved || header.generationKind < 1 || header.generationKind > 2
        || (!header.bootLow && !header.bootHigh)) return false;
    request.target = {{header.bootLow, header.bootHigh}, header.pid, static_cast<nks::GenerationKind>(header.generationKind), header.generation};
    request.command = header.command;
    if (header.command == nks::details::Command::owners || header.command == nks::details::Command::applications)
        return !header.pid && !header.generation && payload.empty();
    if (header.command == nks::details::Command::restartManager) {
        std::uint32_t count{};
        if (header.pid || header.generation || payload.size() < sizeof(count)) return false;
        std::memcpy(&count, payload.data(), sizeof(count));
        return count && count <= nks::details::maximumRestartManagerFiles && readPaths(payload, sizeof(count), count, request.paths);
    }
    if (header.command == nks::details::Command::fileUsers) {
        auto& options = request.fileUsers;
        if (header.pid || header.generation || payload.size() < sizeof(options)) return false;
        std::memcpy(&options, payload.data(), sizeof(options));
        return !options.reserved && options.targetCount && options.targetCount <= nks::details::maximumFileUserTargets
            && readPaths(payload, sizeof(options), options.targetCount, request.paths);
    }
    if (header.command == nks::details::Command::fileSignature) {
        std::uint32_t chars{};
        if (header.pid || header.generation || payload.size() < 4) return false;
        std::memcpy(&chars, payload.data(), 4);
        if (!chars || chars > nks::details::maximumStringChars || payload.size() != 4ull + chars * 2ull) return false;
        request.modulePath.resize(chars); std::memcpy(request.modulePath.data(), payload.data() + 4, chars * sizeof(wchar_t));
        return validText(request.modulePath);
    }
    if (!header.generation) return false;
    if (header.command == nks::details::Command::threads || header.command == nks::details::Command::modules
        || header.command == nks::details::Command::memory || header.command == nks::details::Command::handles) return payload.empty();
    if (header.command == nks::details::Command::handleInfo) {
        if (payload.size() != sizeof(request.handleValue)) return false;
        std::memcpy(&request.handleValue, payload.data(), sizeof(request.handleValue));
        return request.handleValue != 0;
    }
    if (header.command != nks::details::Command::signature || payload.size() < 12) return false;
    std::uint32_t chars{};
    std::memcpy(&request.moduleBase, payload.data(), 8); std::memcpy(&chars, payload.data() + 8, 4);
    if (!request.moduleBase || !chars || chars > nks::details::maximumStringChars || payload.size() != 12ull + chars * 2ull) return false;
    request.modulePath.resize(chars); std::memcpy(request.modulePath.data(), payload.data() + 12, chars * sizeof(wchar_t));
    return validText(request.modulePath);
}

class Payload {
public:
    template<class T> void append(const T& value) {
        static_assert(std::is_trivially_copyable_v<T>);
        appendBytes(&value, sizeof(value));
    }
    void text(std::wstring_view value) {
        if (!validText(value)) throw std::invalid_argument("Invalid UTF-16 response");
        appendBytes(value.data(), value.size() * sizeof(wchar_t));
    }
    std::vector<std::byte> bytes;
private:
    void appendBytes(const void* source, std::size_t count) {
        if (count > nks::details::maximumResponsePayload - bytes.size()) throw std::length_error("Details response exceeds limit");
        if (!count) return;
        if (!bytes.capacity()) bytes.reserve(nks::details::maximumResponsePayload);
        const auto* at = static_cast<const std::byte*>(source);
        bytes.insert(bytes.end(), at, at + count);
    }
};

void responseData(nks::details::Response& header, const nks::ProcessDetailsResult& result, Payload& payload)
{
    header.state = result.state; header.win32Error = result.win32Error; header.ntStatus = result.ntStatus;
    header.architecture = result.architecture;
    header.flags = signatureCommand(header.command) ? nks::details::diskFile : 0;
    if (result.state != nks::details::ResultState::ok) return;
    header.flags |= result.flags;
    if (header.command == nks::details::Command::threads) {
        if (result.threads.empty() || result.threads.size() > nks::details::maximumThreads) throw std::length_error("Invalid thread count");
        header.rowCount = static_cast<std::uint32_t>(result.threads.size());
        for (const auto& thread : result.threads) payload.append(thread);
    } else if (header.command == nks::details::Command::modules) {
        if (result.modules.empty() || result.modules.size() > nks::details::maximumModules) throw std::length_error("Invalid module count");
        header.rowCount = static_cast<std::uint32_t>(result.modules.size());
        for (const auto& module : result.modules) {
            nks::details::Module row{module.base, module.imageSize, static_cast<std::uint32_t>(module.name.size()), static_cast<std::uint32_t>(module.path.size())};
            payload.append(row); payload.text(module.name); payload.text(module.path);
        }
    } else if (signatureCommand(header.command) && result.signature) {
        const auto& signature = *result.signature;
        nks::details::Signature row{signature.state, signature.source, signature.trustCode, 0,
            static_cast<std::uint32_t>(signature.path.size()), static_cast<std::uint32_t>(signature.publisher.size())};
        header.rowCount = 1; payload.append(row); payload.text(signature.path); payload.text(signature.publisher);
    } else if (header.command == nks::details::Command::memory) {
        if (result.memory.empty() || result.memory.size() > nks::details::maximumMemoryRegions) throw std::length_error("Invalid memory region count");
        header.rowCount = static_cast<std::uint32_t>(result.memory.size());
        for (const auto& region : result.memory) payload.append(region);
    } else if (header.command == nks::details::Command::handles) {
        if (result.handles.size() > nks::details::maximumHandles) throw std::length_error("Invalid handle count");
        header.rowCount = static_cast<std::uint32_t>(result.handles.size());
        for (const auto& handle : result.handles) payload.append(handle);
    } else if (header.command == nks::details::Command::handleInfo && result.handleInfo) {
        header.rowCount = 1;
        payload.append(result.handleInfo->info); payload.text(result.handleInfo->type); payload.text(result.handleInfo->name);
    } else if (header.command == nks::details::Command::owners) {
        if (result.owners.empty() || result.owners.size() > nks::details::maximumOwners) throw std::length_error("Invalid owner count");
        header.rowCount = static_cast<std::uint32_t>(result.owners.size());
        for (const auto& owner : result.owners) {
            nks::details::Owner row{owner.identity.pid, static_cast<std::uint32_t>(owner.identity.generationKind), owner.identity.generation,
                static_cast<std::uint32_t>(owner.name.size()), 0};
            payload.append(row); payload.text(owner.name);
        }
    } else if (header.command == nks::details::Command::restartManager) {
        if (result.restartManager.size() > nks::details::maximumRestartManagerProcesses) throw std::length_error("Invalid Restart Manager count");
        header.rowCount = static_cast<std::uint32_t>(result.restartManager.size());
        for (const auto& found : result.restartManager) {
            nks::details::RestartManagerProcess row{found.identity.pid, static_cast<std::uint32_t>(found.identity.generationKind), found.identity.generation,
                found.started100ns, found.applicationType, found.status, found.session, found.restartable ? 1u : 0u,
                static_cast<std::uint32_t>(found.name.size()), static_cast<std::uint32_t>(found.application.size()),
                static_cast<std::uint32_t>(found.service.size()), 0};
            payload.append(row); payload.text(found.name); payload.text(found.application); payload.text(found.service);
        }
    } else if (header.command == nks::details::Command::applications) {
        if (result.applications.size() > nks::details::maximumApplications) throw std::length_error("Invalid application count");
        header.rowCount = static_cast<std::uint32_t>(result.applications.size());
        for (const auto& app : result.applications) {
            nks::details::Application row{app.window, app.owner.pid, static_cast<std::uint32_t>(app.owner.generationKind), app.owner.generation,
                app.host.pid, static_cast<std::uint32_t>(app.host.generationKind), app.host.generation,
                static_cast<std::uint32_t>(app.title.size()), static_cast<std::uint32_t>(app.appId.size()), static_cast<std::uint32_t>(app.package.size()),
                static_cast<std::uint32_t>(app.appIdState), static_cast<std::uint32_t>(app.packageState), app.host.generation ? 1u : 0u};
            payload.append(row); payload.text(app.title); payload.text(app.appId); payload.text(app.package);
        }
    } else throw std::invalid_argument("Missing details result");
    header.payloadBytes = static_cast<std::uint32_t>(payload.bytes.size());
}

/// Writes the frames of a file users scan. When a frame cannot be written nobody reads this worker any more; the scan
/// thread may be blocked in the system for good, so the process ends itself at once.
class FrameSink final : public nks::FileUsersSink {
public:
    FrameSink(HANDLE output, const nks::details::Response& header) : output(output), header(header) {}
    bool frame(const nks::details::FileUsersProgress& progress, std::span<const nks::FileUserFinding> rows, bool last) override
    {
        payload.bytes.clear();
        payload.append(progress);
        for (const auto& found : rows) {
            nks::details::FileUserRow row{found.identity.pid, static_cast<std::uint32_t>(found.identity.generationKind), found.identity.generation,
                found.handle, found.grantedAccess, found.typeIndex, found.match, found.target,
                static_cast<std::uint32_t>(found.name.size()), static_cast<std::uint32_t>(found.path.size()), found.fingerprint};
            payload.append(row); payload.text(found.name); payload.text(found.path);
        }
        auto frame = header;
        frame.state = nks::details::ResultState::ok; frame.flags = last ? 0 : nks::details::moreFrames;
        frame.rowCount = static_cast<std::uint32_t>(rows.size()); frame.payloadBytes = static_cast<std::uint32_t>(payload.bytes.size());
        if (!writeAll(output, &frame, sizeof(frame)) || !writeAll(output, payload.bytes.data(), frame.payloadBytes)) TerminateProcess(GetCurrentProcess(), 4);
        return true;
    }
private:
    HANDLE output;
    nks::details::Response header;
    Payload payload;
};

/// Turns the debug privilege on for the time of a scan when the token holds it, which is the case for an elevated
/// administrator: processes of other users and of the system can then be opened. Any other token stays as it is.
class DebugPrivilege {
public:
    DebugPrivilege()
    {
        TOKEN_PRIVILEGES wanted{};
        wanted.PrivilegeCount = 1; wanted.Privileges[0].Attributes = SE_PRIVILEGE_ENABLED;
        DWORD size = sizeof(previous);
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, &token)) { token = nullptr; return; }
        // The call succeeds even when the token lacks the privilege; the last error tells whether anything changed.
        if (!LookupPrivilegeValueW(nullptr, SE_DEBUG_NAME, &wanted.Privileges[0].Luid)
            || !AdjustTokenPrivileges(token, FALSE, &wanted, sizeof(previous), &previous, &size) || GetLastError() != ERROR_SUCCESS) previous.PrivilegeCount = 0;
    }
    ~DebugPrivilege()
    {
        if (!token) return;
        // Only what the constructor changed is put back.
        if (previous.PrivilegeCount) AdjustTokenPrivileges(token, FALSE, &previous, 0, nullptr, nullptr);
        CloseHandle(token);
    }
    DebugPrivilege(const DebugPrivilege&) = delete;
    DebugPrivilege& operator=(const DebugPrivilege&) = delete;
private:
    HANDLE token{};
    TOKEN_PRIVILEGES previous{};
};

int serveRequest(HANDLE input, HANDLE output, bool server)
{
    nks::details::Request request{};
    bool ended = false;
    if (!readAll(input, &request, sizeof(request), &ended)) return ended && server ? 1 : 3;
    if (request.magicValue != nks::details::magic
        || request.protocolVersion != nks::details::version
        || request.payloadBytes > (pathList(request.command) ? nks::details::maximumPathListPayload : nks::details::maximumRequestPayload)) return 3;
    nks::details::Response response{};
    response.command = request.command; response.requestId = request.requestId;
    response.bootLow = request.bootLow; response.bootHigh = request.bootHigh;
    response.pid = request.pid; response.generationKind = request.generationKind; response.generation = request.generation;
    std::vector<std::byte> bytes;
    try {
        bytes.resize(request.payloadBytes);
        if (!readAll(input, bytes.data(), request.payloadBytes)) return 3;
        if (!server) {
            BYTE extra{}; DWORD received{};
            if (ReadFile(input, &extra, 1, &received, nullptr)) { if (received) return 3; }
            else if (const auto error = GetLastError(); error != ERROR_BROKEN_PIPE && error != ERROR_HANDLE_EOF) return 3;
        }
        nks::ProcessDetailsRequest detail;
        if (!requestData(request, bytes, detail)) response.state = nks::details::ResultState::invalidRequest;
        else if (request.command == nks::details::Command::fileUsers) {
            // The scan sends its own frames; only a failure is answered below, as a last frame without data.
            FrameSink sink(output, response);
            nks::ProcessDetailsResult failure;
            const DebugPrivilege privilege;
            response.state = nks::scanFileUsers(detail, sink, failure);
            if (response.state == nks::details::ResultState::ok) return 0;
            response.win32Error = failure.win32Error; response.ntStatus = failure.ntStatus;
        } else {
            const auto result = nks::readProcessDetails(detail);
            Payload payload; responseData(response, result, payload); bytes = std::move(payload.bytes);
        }
    } catch (const std::bad_alloc&) { response.state = nks::details::ResultState::error; response.win32Error = ERROR_NOT_ENOUGH_MEMORY; }
    catch (const std::length_error&) { response.state = nks::details::ResultState::limitExceeded; response.win32Error = ERROR_INSUFFICIENT_BUFFER; }
    catch (const std::invalid_argument&) { response.state = nks::details::ResultState::error; response.win32Error = ERROR_NO_UNICODE_TRANSLATION; }
    catch (const std::runtime_error&) { response.state = nks::details::ResultState::error; response.win32Error = ERROR_GEN_FAILURE; }
    if (response.state != nks::details::ResultState::ok) {
        response.payloadBytes = response.rowCount = 0; bytes.clear();
        response.flags = signatureCommand(response.command) ? nks::details::diskFile : 0;
    }
    return writeAll(output, &response, sizeof(response)) && writeAll(output, bytes.data(), response.payloadBytes) ? 0 : 4;
}

}

int main(int argc, char** argv)
{
    if (!nks::initializeHelperProcess()) return 2;
    if (argc != 2) return 2;
    const bool server = std::string_view(argv[1]) == "--stdio-server";
    if (!server && std::string_view(argv[1]) != "--stdio") return 2;
    const HANDLE input = GetStdHandle(STD_INPUT_HANDLE), output = GetStdHandle(STD_OUTPUT_HANDLE);
    if (GetFileType(input) != FILE_TYPE_PIPE || GetFileType(output) != FILE_TYPE_PIPE) return 2;
    do {
        const auto status = serveRequest(input, output, server);
        if (status) return status == 1 ? 0 : status;
    } while (server);
    return 0;
}
