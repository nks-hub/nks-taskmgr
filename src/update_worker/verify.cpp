#include "verify.hpp"
#include <cstdio>

namespace nks::update {
namespace {
const char* name(Verdict verdict) noexcept
{
    switch (verdict) {
    case Verdict::accepted: return "accepted";
    case Verdict::unpinned: return "unpinned";
    case Verdict::inaccessible: return "inaccessible";
    case Verdict::signature: return "signature";
    case Verdict::publisher: return "publisher";
    case Verdict::role: return "role";
    case Verdict::size: return "size";
    default: return "failed";
    }
}
}

Verdict classify(const Error& error) noexcept
{
    if (error.status == Status::trustMissing) return Verdict::unpinned;
    switch (error.refusal) {
    case Refusal::inaccessible: return Verdict::inaccessible;
    case Refusal::signature: return Verdict::signature;
    case Refusal::publisher: return Verdict::publisher;
    case Refusal::role: return Verdict::role;
    case Refusal::size: return Verdict::size;
    default: return Verdict::failed;
    }
}

InstallerCheck verifyInstaller(const std::wstring& path) noexcept
{
    InstallerCheck check;
    try {
        // The call that admits a setup everywhere else in the worker, so both always decide alike.
        const auto image = openImage(path, Role::installer);
        check.version = image.version; check.hash = image.hash; check.size = image.size;
        check.verdict = Verdict::accepted;
    } catch (const Error& error) { check.verdict = classify(error); check.windows = error.windows; }
    catch (...) { check.verdict = Verdict::failed; }
    return check;
}

std::string describe(const InstallerCheck& check)
{
    std::string line;
    if (check.verdict == Verdict::accepted) {
        // The version and the hash were validated as ASCII digits, dots, a plus sign and hexadecimal digits.
        line = "ACCEPTED version=";
        for (const auto character : check.version) line += static_cast<char>(character);
        line += " sha256=";
        for (const auto character : hex(check.hash)) line += static_cast<char>(character);
        line += " size=" + std::to_string(check.size);
        return line;
    }
    char error[16]{};
    std::snprintf(error, sizeof(error), "0x%08lx", static_cast<unsigned long>(check.windows));
    return std::string("REFUSED class=") + name(check.verdict) + " code=" + std::to_string(static_cast<int>(check.verdict)) + " error=" + error;
}
}
