#include <phnt_windows.h>
#include <phnt.h>
#include "history_store_internal.hpp"
#include <algorithm>

namespace nks::history {

Clocks systemClocks() noexcept
{
    using InterruptTime = void(WINAPI*)(PULONGLONG);
    // QueryInterruptTime counts through sleep in the same unit as the unbiased clock; kernel32 does not export it.
    static const auto biased = reinterpret_cast<InterruptTime>(
        reinterpret_cast<void*>(GetProcAddress(GetModuleHandleW(L"kernelbase.dll"), "QueryInterruptTime")));
    Clocks clocks;
    FILETIME wall{};
    GetSystemTimePreciseAsFileTime(&wall);
    const auto ticks = (static_cast<std::uint64_t>(wall.dwHighDateTime) << 32 | wall.dwLowDateTime);
    clocks.wallMs = static_cast<std::int64_t>(ticks / 10000) - 11'644'473'600'000;
    ULONGLONG awake{}, uptime{};
    if (QueryUnbiasedInterruptTime(&awake)) clocks.awakeMs = awake / 10000;
    if (biased) { biased(&uptime); clocks.uptimeMs = uptime / 10000; }
    else clocks.uptimeMs = GetTickCount64();
    return clocks;
}

BootIdentifier currentBoot() noexcept
{
    SYSTEM_BOOT_ENVIRONMENT_INFORMATION environment{};
    ULONG returned = 0;
    BootIdentifier id;
    static_assert(sizeof(id) == sizeof(environment.BootIdentifier));
    if (NT_SUCCESS(NtQuerySystemInformation(SystemBootEnvironmentInformation, &environment, sizeof(environment), &returned))
        && returned == sizeof(environment)) std::memcpy(&id, &environment.BootIdentifier, sizeof(id));
    return id;
}

namespace files {
namespace {
constexpr std::wstring_view prefix = L"nkh-", dataSuffix = L".dat", temporarySuffix = L".tmp";

[[noreturn]] void fail(ErrorKind kind, DWORD code, const char* message)
{
    throw StoreError(kind, code ? code : ERROR_GEN_FAILURE, message);
}

[[noreturn]] void failStatus(NTSTATUS status, const char* message)
{
    const auto kind = status == STATUS_REPARSE_POINT_ENCOUNTERED || status == STATUS_STOPPED_ON_SYMLINK
        || status == STATUS_FILE_IS_A_DIRECTORY || status == STATUS_NOT_A_DIRECTORY ? ErrorKind::untrusted
        : status == STATUS_SHARING_VIOLATION ? ErrorKind::busy : ErrorKind::io;
    fail(kind, RtlNtStatusToDosError(status), message);
}

bool missing(NTSTATUS status) noexcept
{
    return status == STATUS_OBJECT_NAME_NOT_FOUND || status == STATUS_OBJECT_PATH_NOT_FOUND || status == STATUS_NO_SUCH_FILE;
}

HANDLE openRelative(HANDLE parent, std::wstring_view leaf, ACCESS_MASK access, ULONG share, ULONG disposition, ULONG options,
    ULONG objectFlags, NTSTATUS& status, ULONG_PTR* information = nullptr) noexcept
{
    UNICODE_STRING name{};
    name.Buffer = const_cast<PWSTR>(leaf.data());
    name.Length = name.MaximumLength = static_cast<USHORT>(leaf.size() * sizeof(wchar_t));
    OBJECT_ATTRIBUTES attributes{};
    InitializeObjectAttributes(&attributes, &name, OBJ_CASE_INSENSITIVE | objectFlags, parent, nullptr);
    IO_STATUS_BLOCK io{};
    HANDLE raw = nullptr;
    status = NtCreateFile(&raw, access | SYNCHRONIZE, &attributes, &io, nullptr, FILE_ATTRIBUTE_NORMAL, share, disposition,
        options | FILE_SYNCHRONOUS_IO_NONALERT, nullptr, 0);
    if (information) *information = io.Information;
    return NT_SUCCESS(status) ? raw : nullptr;
}

bool validComponent(std::wstring_view name) noexcept
{
    if (name.empty() || name.size() > 255 || name == L"." || name == L".." || name.back() == L' ' || name.back() == L'.') return false;
    return std::none_of(name.begin(), name.end(), [](wchar_t c) { return c < 32 || std::wstring_view(L"<>:\"/\\|?*").find(c) != std::wstring_view::npos; });
}

DWORD attributesOf(HANDLE file)
{
    FILE_ATTRIBUTE_TAG_INFO tag{};
    if (!GetFileInformationByHandleEx(file, FileAttributeTagInfo, &tag, sizeof(tag))) fail(ErrorKind::io, GetLastError(), "History store attributes are unavailable");
    return tag.FileAttributes;
}

void requireRegular(HANDLE file)
{
    FILE_STANDARD_INFO standard{};
    if (GetFileType(file) != FILE_TYPE_DISK || !GetFileInformationByHandleEx(file, FileStandardInfo, &standard, sizeof(standard)))
        fail(ErrorKind::untrusted, ERROR_CANT_ACCESS_FILE, "History store entry is not a disk file");
    if ((attributesOf(file) & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DEVICE))
        || standard.Directory || standard.NumberOfLinks != 1)
        fail(ErrorKind::untrusted, ERROR_CANT_ACCESS_FILE, "History store entry is not a regular file with one link");
}

std::optional<std::uint32_t> parseDay(std::wstring_view name, bool& temporary) noexcept
{
    if (name.size() != prefix.size() + 8 + dataSuffix.size() || name.substr(0, prefix.size()) != prefix) return {};
    const auto suffix = name.substr(prefix.size() + 8);
    temporary = suffix == temporarySuffix;
    if (!temporary && suffix != dataSuffix) return {};
    std::uint32_t day{};
    for (const auto digit : name.substr(prefix.size(), 8)) {
        if (digit < L'0' || digit > L'9') return {};
        day = day * 10 + static_cast<std::uint32_t>(digit - L'0');
    }
    return format::dayStart(day) ? std::optional(day) : std::nullopt;
}
}

void Handle::reset(void* next) noexcept
{
    if (value) CloseHandle(value);
    value = next;
}

std::wstring dayName(std::uint32_t day, bool temporary)
{
    wchar_t digits[9]{};
    for (int i = 7; i >= 0; --i, day /= 10) digits[i] = static_cast<wchar_t>(L'0' + day % 10);
    return std::wstring(prefix) + digits + std::wstring(temporary ? temporarySuffix : dataSuffix);
}

bool elevated() noexcept
{
    HANDLE raw = nullptr;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &raw)) return true;
    Handle token(raw);
    TOKEN_ELEVATION elevation{};
    DWORD size = 0;
    // An unreadable token is treated as elevated, the stricter of the two.
    return !GetTokenInformation(token.get(), TokenElevation, &elevation, sizeof(elevation), &size) || elevation.TokenIsElevated != 0;
}

Directory::Directory(const std::wstring& path, bool create, bool strict) : listBuffer(64 * 1024)
{
    const auto letter = path.size() >= 3 ? path[0] : L'\0';
    if (path.size() > 32000 || !((letter >= L'A' && letter <= L'Z') || (letter >= L'a' && letter <= L'z')) || path[1] != L':' || path[2] != L'\\')
        fail(ErrorKind::invalidArgument, ERROR_BAD_PATHNAME, "History directory must be an absolute path on a local drive");
    std::vector<std::wstring_view> components;
    const std::wstring_view rest(path.data() + 3, path.size() - 3);
    for (std::size_t at = 0; at < rest.size();) {
        const auto end = std::min(rest.find(L'\\', at), rest.size());
        const auto component = rest.substr(at, end - at);
        if (!validComponent(component)) fail(ErrorKind::invalidArgument, ERROR_BAD_PATHNAME, "History directory has an invalid path component");
        components.push_back(component);
        at = end + 1;
    }
    const auto root = path.substr(0, 3);
    const auto drive = GetDriveTypeW(root.c_str());
    if (components.empty() || (drive != DRIVE_FIXED && drive != DRIVE_REMOVABLE && drive != DRIVE_RAMDISK))
        fail(ErrorKind::invalidArgument, ERROR_BAD_PATHNAME, "History directory must be a folder on a local drive");
    Handle current(CreateFileW(root.c_str(), FILE_READ_ATTRIBUTES | FILE_TRAVERSE | SYNCHRONIZE,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, nullptr));
    if (current.get() == INVALID_HANDLE_VALUE) { const auto error = GetLastError(); current.release(); fail(ErrorKind::io, error, "History drive cannot be opened"); }
    for (std::size_t i = 0; i < components.size(); ++i) {
        const bool last = i + 1 == components.size(), checked = strict || last;
        NTSTATUS status{};
        // Only the store folder is listed. The folders above it are passed through and looked at, and an account may be
        // allowed no more than that there. Both kinds of access make Windows record the share mode: without delete
        // sharing the store folder cannot be renamed or replaced.
        const ACCESS_MASK access = FILE_READ_ATTRIBUTES | FILE_TRAVERSE | (last ? FILE_LIST_DIRECTORY : 0);
        Handle next(openRelative(current.get(), components[i], access,
            last ? FILE_SHARE_READ | FILE_SHARE_WRITE : FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            create ? FILE_OPEN_IF : FILE_OPEN, FILE_DIRECTORY_FILE | (checked ? FILE_OPEN_REPARSE_POINT : 0),
            strict ? OBJ_DONT_REPARSE : 0, status));
        if (!next) {
            if (missing(status)) fail(ErrorKind::io, ERROR_PATH_NOT_FOUND, "History directory does not exist");
            failStatus(status, "History directory cannot be opened");
        }
        const auto attributes = attributesOf(next.get());
        if (!(attributes & FILE_ATTRIBUTE_DIRECTORY) || (checked && (attributes & FILE_ATTRIBUTE_REPARSE_POINT)))
            fail(ErrorKind::untrusted, ERROR_CANT_ACCESS_FILE, "History directory path leads through a link");
        current = std::move(next);
    }
    handle = std::move(current);
}

Handle Directory::open(std::wstring_view leaf, Access access, Create create, bool* created) const
{
    constexpr ULONG shareAll = FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE;
    ACCESS_MASK rights = FILE_GENERIC_READ;
    ULONG share = shareAll;
    switch (access) {
    case Access::read: break;
    case Access::readStable: share = FILE_SHARE_READ; break;
    case Access::write: rights = FILE_GENERIC_READ | FILE_GENERIC_WRITE; share = FILE_SHARE_READ; break;
    case Access::writeTemporary: rights = FILE_GENERIC_READ | FILE_GENERIC_WRITE | DELETE; share = FILE_SHARE_READ; break;
    case Access::remove: rights = DELETE | FILE_READ_ATTRIBUTES; break;
    case Access::lock: rights = FILE_WRITE_DATA | FILE_READ_ATTRIBUTES; share = FILE_SHARE_READ; break;
    case Access::probe: rights = FILE_WRITE_DATA | FILE_READ_ATTRIBUTES; break;
    }
    if (created) *created = false;
    bool temporary = false;
    if (leaf != lockName && !parseDay(leaf, temporary)) fail(ErrorKind::invalidArgument, ERROR_INVALID_NAME, "Not a history store file name");
    NTSTATUS status{};
    ULONG_PTR information{};
    Handle file(openRelative(handle.get(), leaf, rights, share,
        create == Create::existing ? FILE_OPEN : create == Create::always ? FILE_OPEN_IF : FILE_CREATE,
        FILE_NON_DIRECTORY_FILE | FILE_OPEN_REPARSE_POINT, OBJ_DONT_REPARSE, status, &information));
    if (!file) {
        if (missing(status) && create == Create::existing) return {};
        failStatus(status, "History store file cannot be opened");
    }
    requireRegular(file.get());
    if (created) *created = information == FILE_CREATED;
    return file;
}

std::vector<DayEntry> Directory::list() const
{
    std::lock_guard lock(listMutex);
    std::vector<DayEntry> result;
    constexpr auto fixed = offsetof(FILE_ID_BOTH_DIR_INFO, FileName);
    std::size_t seen = 0;
    bool more = true;
    for (bool first = true; more; first = false) {
        std::fill(listBuffer.begin(), listBuffer.end(), std::byte{});
        if (!GetFileInformationByHandleEx(handle.get(), first ? FileIdBothDirectoryRestartInfo : FileIdBothDirectoryInfo,
            listBuffer.data(), static_cast<DWORD>(listBuffer.size()))) {
            const auto error = GetLastError();
            if (error == ERROR_NO_MORE_FILES) break;
            fail(ErrorKind::io, error, "History directory cannot be listed");
        }
        for (std::size_t at = 0;;) {
            if (listBuffer.size() - at < fixed) fail(ErrorKind::io, ERROR_INVALID_DATA, "History directory listing is malformed");
            FILE_ID_BOTH_DIR_INFO info{};
            std::memcpy(&info, listBuffer.data() + at, fixed);
            if (info.FileNameLength % sizeof(wchar_t) || info.FileNameLength > listBuffer.size() - at - fixed)
                fail(ErrorKind::io, ERROR_INVALID_DATA, "History directory listing is malformed");
            // Our names are 16 characters; longer ones are not copied at all.
            wchar_t name[20]{};
            const auto units = info.FileNameLength / sizeof(wchar_t);
            bool temporary = false;
            if (units < std::size(name)) {
                std::memcpy(name, listBuffer.data() + at + fixed, info.FileNameLength);
                const auto day = parseDay(std::wstring_view(name, units), temporary);
                if (day && !(info.FileAttributes & FILE_ATTRIBUTE_DIRECTORY) && result.size() < maximumDayFiles)
                    result.push_back({*day, temporary, static_cast<std::uint64_t>(std::max<LONGLONG>(info.EndOfFile.QuadPart, 0))});
            }
            if (++seen >= maximumListedEntries) { more = false; break; }
            if (!info.NextEntryOffset) break;
            if (info.NextEntryOffset > listBuffer.size() - at) fail(ErrorKind::io, ERROR_INVALID_DATA, "History directory listing is malformed");
            at += info.NextEntryOffset;
        }
    }
    std::sort(result.begin(), result.end(), [](const DayEntry& left, const DayEntry& right) {
        return left.day != right.day ? left.day < right.day : left.temporary < right.temporary;
    });
    return result;
}

void Directory::rename(void* file, std::wstring_view leaf)
{
    bool temporary = false;
    if (!parseDay(leaf, temporary)) fail(ErrorKind::invalidArgument, ERROR_INVALID_NAME, "Not a history store file name");
    // A bare name without a root directory renames within the directory the file lives in. The Win32 call is of no use
    // here: it resolves such a name against the current directory of the process.
    constexpr auto fixed = offsetof(FILE_RENAME_INFORMATION_EX, FileName);
    const auto bytes = leaf.size() * sizeof(wchar_t);
    std::vector<std::byte> buffer(std::max(sizeof(FILE_RENAME_INFORMATION_EX), fixed + bytes));
    FILE_RENAME_INFORMATION_EX info{};
    info.FileNameLength = static_cast<ULONG>(bytes);
    std::memcpy(buffer.data() + fixed, leaf.data(), bytes);
    const auto attempt = [&](FILE_INFORMATION_CLASS kind, ULONG flags) {
        info.Flags = flags;
        std::memcpy(buffer.data(), &info, fixed);
        IO_STATUS_BLOCK io{};
        return NtSetInformationFile(file, &io, buffer.data(), static_cast<ULONG>(buffer.size()), kind);
    };
    // POSIX semantics replace a file that a reader still holds open; file systems without them get the plain replace.
    auto status = attempt(FileRenameInformationEx, FILE_RENAME_REPLACE_IF_EXISTS | FILE_RENAME_POSIX_SEMANTICS);
    if (!NT_SUCCESS(status)) status = attempt(FileRenameInformation, FILE_RENAME_REPLACE_IF_EXISTS);
    if (NT_SUCCESS(status)) return;
    fail(status == STATUS_SHARING_VIOLATION || status == STATUS_ACCESS_DENIED ? ErrorKind::busy : ErrorKind::io,
        RtlNtStatusToDosError(status), "History store file cannot be replaced");
}

void Directory::remove(void* file)
{
    FILE_DISPOSITION_INFO_EX modern{};
    modern.Flags = FILE_DISPOSITION_FLAG_DELETE | FILE_DISPOSITION_FLAG_POSIX_SEMANTICS;
    if (SetFileInformationByHandle(file, FileDispositionInfoEx, &modern, sizeof(modern))) return;
    FILE_DISPOSITION_INFO plain{};
    plain.DeleteFile = TRUE;
    if (!SetFileInformationByHandle(file, FileDispositionInfo, &plain, sizeof(plain)))
        fail(ErrorKind::io, GetLastError(), "History store file cannot be deleted");
}

std::uint64_t size(void* file)
{
    LARGE_INTEGER value{};
    if (!GetFileSizeEx(file, &value) || value.QuadPart < 0) fail(ErrorKind::io, GetLastError(), "History store file size is unavailable");
    return static_cast<std::uint64_t>(value.QuadPart);
}

FileIdentity identity(void* file)
{
    FILE_ID_INFO info{};
    if (!GetFileInformationByHandleEx(file, FileIdInfo, &info, sizeof(info))) fail(ErrorKind::io, GetLastError(), "History store file identity is unavailable");
    FileIdentity result;
    result.volume = info.VolumeSerialNumber;
    std::memcpy(result.id.data(), info.FileId.Identifier, result.id.size());
    return result;
}

std::size_t readAt(void* file, std::uint64_t offset, std::span<std::byte> out)
{
    std::size_t total = 0;
    while (total < out.size()) {
        OVERLAPPED position{};
        position.Offset = static_cast<DWORD>(offset + total);
        position.OffsetHigh = static_cast<DWORD>((offset + total) >> 32);
        DWORD read = 0;
        const auto wanted = static_cast<DWORD>(std::min<std::size_t>(out.size() - total, 1u << 30));
        if (!ReadFile(file, out.data() + total, wanted, &read, &position)) {
            // With an explicit offset Windows reports the end of the file as this error instead of a count of zero.
            const auto error = GetLastError();
            if (error == ERROR_HANDLE_EOF) break;
            throw ReadError(error ? error : ERROR_GEN_FAILURE);
        }
        if (read == 0) break;
        total += read;
    }
    return total;
}

void writeAt(void* file, std::uint64_t offset, std::span<const std::byte> data)
{
    for (std::size_t total = 0; total < data.size();) {
        OVERLAPPED position{};
        position.Offset = static_cast<DWORD>(offset + total);
        position.OffsetHigh = static_cast<DWORD>((offset + total) >> 32);
        DWORD written = 0;
        const auto wanted = static_cast<DWORD>(std::min<std::size_t>(data.size() - total, 1u << 30));
        if (!WriteFile(file, data.data() + total, wanted, &written, &position)) fail(ErrorKind::io, GetLastError(), "History store write failed");
        if (written == 0) fail(ErrorKind::io, ERROR_DISK_FULL, "History store write made no progress");
        total += written;
    }
}

void truncate(void* file, std::uint64_t size)
{
    FILE_END_OF_FILE_INFO end{};
    end.EndOfFile.QuadPart = static_cast<LONGLONG>(size);
    if (!SetFileInformationByHandle(file, FileEndOfFileInfo, &end, sizeof(end))) fail(ErrorKind::io, GetLastError(), "History store file cannot be truncated");
}

void flush(void* file)
{
    if (!FlushFileBuffers(file)) fail(ErrorKind::io, GetLastError(), "History store flush failed");
}

RecordReader::RecordReader(void* file, std::uint64_t start, std::uint64_t limit)
    : file(file), position(std::min(start, limit)), limit(limit), block(blockBytes)
{
    static_assert(blockBytes >= format::recordHeaderSize + format::maximumRecord);
}

bool RecordReader::ensure(std::size_t bytes)
{
    if (limit - position < bytes) return false;
    if (position >= blockStart && position - blockStart <= blockSize && blockSize - (position - blockStart) >= bytes) return true;
    const auto wanted = static_cast<std::size_t>(std::min<std::uint64_t>(block.size(), limit - position));
    // Emptied first, so that a read that throws leaves no block that claims bytes it does not hold.
    blockStart = position;
    blockSize = 0;
    blockSize = readAt(file, position, std::span(block).first(wanted));
    return blockSize >= bytes;
}

bool RecordReader::next(format::RecordType& type, std::span<const std::byte>& payload)
{
    if (!ensure(format::recordHeaderSize)) return false;
    std::uint32_t head, stored;
    std::memcpy(&head, block.data() + (position - blockStart), sizeof(head));
    std::memcpy(&stored, block.data() + (position - blockStart) + sizeof(head), sizeof(stored));
    const auto kind = head & 0xff, length = head >> 8;
    if (kind < static_cast<unsigned>(format::RecordType::session) || kind > static_cast<unsigned>(format::RecordType::frame)
        || length > format::maximumRecord || !ensure(format::recordHeaderSize + length)) return false;
    const auto* record = block.data() + (position - blockStart);
    payload = std::span<const std::byte>(record + format::recordHeaderSize, length);
    if (format::crc32c(payload, format::crc32c({record, sizeof(head)})) != stored) return false;
    type = static_cast<format::RecordType>(kind);
    position += format::recordHeaderSize + length;
    return true;
}

}
}
