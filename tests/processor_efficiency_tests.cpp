#include "collectors/processor_query.hpp"
#include <bit>
#include <cstring>
#include <iostream>
#include <stdexcept>

namespace {
void require(bool value, const char* text) { if (!value) throw std::runtime_error(text); }

constexpr std::size_t coreHeader = offsetof(SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX, Processor.GroupMask);

struct Mask { WORD group; KAFFINITY mask; };

/// Appends a processor core record the way GetLogicalProcessorInformationEx lays it out.
void core(std::vector<std::byte>& buffer, BYTE efficiencyClass, std::initializer_list<Mask> masks, std::size_t declaredGroups = 0, std::size_t declaredSize = 0)
{
    const auto size = coreHeader + masks.size() * sizeof(GROUP_AFFINITY);
    const auto offset = buffer.size();
    buffer.resize(offset + size);
    const LOGICAL_PROCESSOR_RELATIONSHIP relationship = RelationProcessorCore;
    const DWORD recordSize = static_cast<DWORD>(declaredSize ? declaredSize : size);
    std::memcpy(buffer.data() + offset, &relationship, sizeof(relationship));
    std::memcpy(buffer.data() + offset + 4, &recordSize, sizeof(recordSize));
    buffer[offset + 8 + 1] = static_cast<std::byte>(efficiencyClass);
    const WORD groups = static_cast<WORD>(declaredGroups ? declaredGroups : masks.size());
    std::memcpy(buffer.data() + offset + 8 + 22, &groups, sizeof(groups));
    std::size_t at = offset + coreHeader;
    for (const auto& item : masks) {
        GROUP_AFFINITY affinity{};
        affinity.Mask = item.mask; affinity.Group = item.group;
        std::memcpy(buffer.data() + at, &affinity, sizeof(affinity));
        at += sizeof(affinity);
    }
}

void other(std::vector<std::byte>& buffer, LOGICAL_PROCESSOR_RELATIONSHIP relationship, DWORD size)
{
    const auto offset = buffer.size();
    buffer.resize(offset + size);
    std::memcpy(buffer.data() + offset, &relationship, sizeof(relationship));
    std::memcpy(buffer.data() + offset + 4, &size, sizeof(size));
}

std::vector<nks::LogicalProcessor> processors(WORD group, unsigned count)
{
    std::vector<nks::LogicalProcessor> result;
    for (unsigned i = 0; i < count; ++i) { nks::LogicalProcessor processor; processor.group = group; processor.index = static_cast<std::uint16_t>(i); result.push_back(processor); }
    return result;
}

void hybridLayout()
{
    std::vector<std::byte> buffer;
    other(buffer, RelationCache, 64);
    core(buffer, 1, {{0, 0x03}});
    core(buffer, 1, {{0, 0x0c}});
    core(buffer, 0, {{0, 0x10}});
    other(buffer, RelationProcessorPackage, 80);
    core(buffer, 0, {{0, 0x20}});
    core(buffer, 2, {{1, 0x01}});
    const auto cores = nks::parseCoreEfficiency(buffer);
    require(cores.size() == 5 && cores[0].mask == 0x03 && cores[0].efficiencyClass == 1 && cores[2].efficiencyClass == 0 && cores[4].group == 1,
        "The core records were not read between records of other kinds");
    auto first = processors(0, 8);
    nks::applyCoreEfficiency(first, cores);
    require(first[0].efficiencyKnown && first[0].efficiencyClass == 1 && first[3].efficiencyClass == 1 && first[4].efficiencyKnown
        && first[4].efficiencyClass == 0 && first[5].efficiencyClass == 0, "Processors got the class of another core");
    require(!first[6].efficiencyKnown && first[6].efficiencyClass == 0 && !first[7].efficiencyKnown, "A processor of no listed core got a class");
    require(nks::hasEfficiencyClasses(first), "A processor with two classes was not seen as hybrid");
    auto second = processors(1, 2);
    nks::applyCoreEfficiency(second, cores);
    require(second[0].efficiencyKnown && second[0].efficiencyClass == 2 && !second[1].efficiencyKnown, "A second processor group was mixed up with the first");
    // A mask of 64 processors, and an index that no mask can hold.
    std::vector<std::byte> wide;
    core(wide, 3, {{0, ~static_cast<KAFFINITY>(0)}});
    const auto cover = nks::parseCoreEfficiency(wide);
    auto last = processors(0, 64);
    nks::applyCoreEfficiency(last, cover);
    require(last[63].efficiencyKnown && last[63].efficiencyClass == 3, "Processor 63 of a group was not covered");
    nks::LogicalProcessor beyond; beyond.index = 64; beyond.efficiencyKnown = true; beyond.efficiencyClass = 9;
    nks::applyCoreEfficiency(std::span(&beyond, 1), cover);
    require(!beyond.efficiencyKnown && beyond.efficiencyClass == 0, "An index of 64 was given a class");
    std::cout << "PASS core efficiency layout\n";
}

void singleClass()
{
    std::vector<std::byte> buffer;
    core(buffer, 0, {{0, 0x03}}); core(buffer, 0, {{0, 0x0c}});
    auto uniform = processors(0, 4);
    nks::applyCoreEfficiency(uniform, nks::parseCoreEfficiency(buffer));
    require(uniform[0].efficiencyKnown && !nks::hasEfficiencyClasses(uniform), "Equal classes were seen as hybrid");
    std::vector<std::byte> faster;
    core(faster, 1, {{0, 0x0f}});
    nks::applyCoreEfficiency(uniform, nks::parseCoreEfficiency(faster));
    require(!nks::hasEfficiencyClasses(uniform), "A single class above zero was seen as hybrid");
    std::vector<std::byte> partial;
    core(partial, 1, {{0, 0x01}});
    auto some = processors(0, 3);
    nks::applyCoreEfficiency(some, nks::parseCoreEfficiency(partial));
    require(!nks::hasEfficiencyClasses(some), "Unknown processors counted as a second class");
    require(!nks::hasEfficiencyClasses({}), "No processors were seen as hybrid");
    std::cout << "PASS core efficiency single class\n";
}

void damagedBuffers()
{
    std::vector<std::byte> empty;
    require(nks::parseCoreEfficiency(empty).empty(), "An empty buffer gave cores");
    auto unknown = processors(0, 2);
    unknown[0].efficiencyKnown = true; unknown[0].efficiencyClass = 5;
    nks::applyCoreEfficiency(unknown, {});
    require(!unknown[0].efficiencyKnown && unknown[0].efficiencyClass == 0, "A stale class survived a list without cores");

    std::vector<std::byte> good;
    core(good, 1, {{0, 0x01}});
    core(good, 0, {{0, 0x02}});
    auto cut = good; cut.resize(cut.size() - 1);
    require(nks::parseCoreEfficiency(cut).empty(), "A buffer cut inside a record gave cores");
    auto tail = good; tail.resize(tail.size() + 4);
    require(nks::parseCoreEfficiency(tail).empty(), "Bytes after the last record gave cores");
    std::vector<std::byte> oversize;
    core(oversize, 1, {{0, 0x01}}, 0, 4096);
    require(nks::parseCoreEfficiency(oversize).empty(), "A record larger than the buffer was read");
    std::vector<std::byte> tiny;
    core(tiny, 1, {{0, 0x01}}, 0, 4);
    require(nks::parseCoreEfficiency(tiny).empty(), "A record smaller than its header was read");
    std::vector<std::byte> noGroups;
    core(noGroups, 1, {{0, 0x01}}, 1);
    const WORD zero = 0;
    std::memcpy(noGroups.data() + 8 + 22, &zero, sizeof(zero));
    require(nks::parseCoreEfficiency(noGroups).empty(), "A core without a group was read");
    std::vector<std::byte> manyGroups;
    core(manyGroups, 1, {{0, 0x01}}, 3);
    require(nks::parseCoreEfficiency(manyGroups).empty(), "More groups than the record holds were read");
    std::vector<std::byte> shortRecord;
    other(shortRecord, RelationProcessorCore, 16);
    require(nks::parseCoreEfficiency(shortRecord).empty(), "A core record without room for a group was read");
    std::cout << "PASS core efficiency damaged buffers\n";
}

void liveMachine()
{
    const auto cores = nks::queryCoreEfficiency();
    require(!cores.empty(), "Windows reported no processor core");
    unsigned covered = 0;
    for (const auto& item : cores) { require(item.mask != 0, "A core without processors"); covered += static_cast<unsigned>(std::popcount(item.mask)); }
    require(covered == GetActiveProcessorCount(ALL_PROCESSOR_GROUPS), "The cores do not cover every active processor");
    std::cout << "PASS live core efficiency: " << cores.size() << " cores\n";
}
}

int main()
{
    try {
        hybridLayout(); singleClass(); damagedBuffers(); liveMachine();
        std::cout << "Core efficiency checks passed\n";
        return 0;
    } catch (const std::exception& error) { std::cerr << "Core efficiency checks failed: " << error.what() << '\n'; return 1; }
}
