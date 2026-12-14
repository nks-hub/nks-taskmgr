// Measures how long a program takes to show the result of an input.
//
// Input goes in through SendInput, frames come from Windows.Graphics.Capture of the program's window. A frame counts
// as a change when at least --min-pixels pixels of its region differ from the previous frame. For every trial the
// tool reports the time from just before the input to the first changed frame ("first") and to the last frame of the
// first burst of changes ("settled"; a gap of --cluster-ms ends the burst). Subjects (programs) alternate within
// every repeat so that drift of the machine hits all of them alike.
//
// usage: nks-ui-latency --scenario <name> --out <csv> [--repeats N] [--warmup N] [--quiet-ms N] [--cluster-ms N]
//                       [--min-pixels N] [--max-ms N]
//                       --subject "label|pid|roi|pre|do|undo"   (repeatable)
//        nks-ui-latency --scenario <name> --out <csv> --launch "label|exe|arguments" [--repeats N] [...]
// roi is "x,y,w,h" in screen pixels or empty for the whole window. Actions are separated by ';':
//   click:x,y  rclick:x,y  move:x,y  key:VK[+VK...]  type:text  wheel:count,delta,periodMs  wait:ms  min  restore
//   exec:path?arguments  foreground
// Screen coordinates are physical pixels. Nothing is measured before a trial has been quiet for --quiet-ms.

#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <Windows.Graphics.Capture.Interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>
#include <d3d11_4.h>
#include <dwmapi.h>

#include <algorithm>
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <iostream>
#include <memory>
#include <mutex>
#include <sstream>
#include <string>
#include <thread>
#include <vector>

namespace {

using namespace winrt::Windows::Graphics::Capture;
using winrt::Windows::Graphics::DirectX::DirectXPixelFormat;

LONGLONG g_frequency = 1;

LONGLONG nowTicks()
{
    LARGE_INTEGER value;
    QueryPerformanceCounter(&value);
    return value.QuadPart;
}

double toMs(LONGLONG ticks) { return static_cast<double>(ticks) * 1000.0 / static_cast<double>(g_frequency); }

struct Options {
    std::string scenario = "scenario", out;
    int repeats = 20, warmup = 2, quietMs = 400, clusterMs = 200, minPixels = 1500, maxMs = 5000;
};

struct FrameRecord {
    LONGLONG arrival{};
    LONGLONG system100ns{};
    std::uint32_t changed{};
};

/// Captures one window and keeps, for every delivered frame, when it arrived and how many pixels of the region changed.
class Watcher {
public:
    Watcher(HWND window, winrt::com_ptr<ID3D11Device> device, winrt::com_ptr<ID3D11DeviceContext> context, std::mutex& deviceGate, RECT screenRegion, int minPixels)
        : window_(window), device_(std::move(device)), context_(std::move(context)), deviceGate_(deviceGate), minPixels_(minPixels)
    {
        RECT bounds{};
        DwmGetWindowAttribute(window, DWMWA_EXTENDED_FRAME_BOUNDS, &bounds, sizeof(bounds));
        origin_ = {bounds.left, bounds.top};
        if (screenRegion.right > screenRegion.left && screenRegion.bottom > screenRegion.top)
            region_ = {screenRegion.left - bounds.left, screenRegion.top - bounds.top, screenRegion.right - bounds.left, screenRegion.bottom - bounds.top};
        else
            region_ = {0, 0, bounds.right - bounds.left, bounds.bottom - bounds.top};
        auto interop = winrt::get_activation_factory<GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
        GraphicsCaptureItem item{nullptr};
        winrt::check_hresult(interop->CreateForWindow(window, winrt::guid_of<GraphicsCaptureItem>(), winrt::put_abi(item)));
        winrt::com_ptr<IDXGIDevice> dxgi = device_.as<IDXGIDevice>();
        winrt::com_ptr<::IInspectable> inspectable;
        winrt::check_hresult(CreateDirect3D11DeviceFromDXGIDevice(dxgi.get(), inspectable.put()));
        winrt::Windows::Graphics::DirectX::Direct3D11::IDirect3DDevice winrtDevice = inspectable.as<winrt::Windows::Graphics::DirectX::Direct3D11::IDirect3DDevice>();
        pool_ = Direct3D11CaptureFramePool::CreateFreeThreaded(winrtDevice, DirectXPixelFormat::B8G8R8A8UIntNormalized, 4, item.Size());
        token_ = pool_.FrameArrived([this](Direct3D11CaptureFramePool const& sender, winrt::Windows::Foundation::IInspectable const&) { onFrame(sender); });
        session_ = pool_.CreateCaptureSession(item);
        session_.IsCursorCaptureEnabled(false);
        session_.StartCapture();
    }

    ~Watcher()
    {
        if (pool_) pool_.FrameArrived(token_);
        if (session_) session_.Close();
        if (pool_) pool_.Close();
    }

    Watcher(const Watcher&) = delete;
    Watcher& operator=(const Watcher&) = delete;

    HWND window() const { return window_; }

    void reset()
    {
        std::lock_guard lock(gate_);
        frames_.clear();
    }

    std::vector<FrameRecord> frames()
    {
        std::lock_guard lock(gate_);
        return frames_;
    }

    /// Arrival time of the newest changed frame, or 0 when no frame changed since the last reset.
    LONGLONG lastChange()
    {
        std::lock_guard lock(gate_);
        for (auto it = frames_.rbegin(); it != frames_.rend(); ++it)
            if (it->changed >= static_cast<std::uint32_t>(minPixels_)) return it->arrival;
        return 0;
    }

    LONGLONG lastChangeEver() const { return lastEver_.load(); }
    std::uint64_t frameCount() const { return total_.load(); }

private:
    void onFrame(Direct3D11CaptureFramePool const& sender)
    {
        const LONGLONG arrival = nowTicks();
        for (;;) {
            auto frame = sender.TryGetNextFrame();
            if (!frame) return;
            try { handle(frame, arrival); } catch (const winrt::hresult_error&) { }
        }
    }

    void handle(Direct3D11CaptureFrame const& frame, LONGLONG arrival)
    {
        auto access = frame.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
        winrt::com_ptr<ID3D11Texture2D> texture;
        winrt::check_hresult(access->GetInterface(winrt::guid_of<ID3D11Texture2D>(), texture.put_void()));
        D3D11_TEXTURE2D_DESC description{};
        texture->GetDesc(&description);
        std::uint32_t changed = 0;
        {
            std::lock_guard device(deviceGate_);
            if (!staging_ || description.Width != width_ || description.Height != height_) {
                description.Usage = D3D11_USAGE_STAGING; description.BindFlags = 0; description.MiscFlags = 0;
                description.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
                staging_ = nullptr;
                winrt::check_hresult(device_->CreateTexture2D(&description, nullptr, staging_.put()));
                width_ = description.Width; height_ = description.Height;
                previous_.clear();
            }
            context_->CopyResource(staging_.get(), texture.get());
            D3D11_MAPPED_SUBRESOURCE mapped{};
            winrt::check_hresult(context_->Map(staging_.get(), 0, D3D11_MAP_READ, 0, &mapped));
            const int left = std::clamp<int>(region_.left, 0, static_cast<int>(width_)), right = std::clamp<int>(region_.right, 0, static_cast<int>(width_));
            const int top = std::clamp<int>(region_.top, 0, static_cast<int>(height_)), bottom = std::clamp<int>(region_.bottom, 0, static_cast<int>(height_));
            const std::size_t rowPixels = static_cast<std::size_t>(std::max(0, right - left));
            std::vector<std::uint32_t> current(rowPixels * static_cast<std::size_t>(std::max(0, bottom - top)));
            for (int y = top; y < bottom; ++y) {
                const auto* row = reinterpret_cast<const std::uint32_t*>(static_cast<const char*>(mapped.pData) + static_cast<std::size_t>(y) * mapped.RowPitch) + left;
                std::memcpy(current.data() + static_cast<std::size_t>(y - top) * rowPixels, row, rowPixels * sizeof(std::uint32_t));
            }
            context_->Unmap(staging_.get(), 0);
            if (previous_.size() == current.size())
                for (std::size_t i = 0; i < current.size(); ++i) changed += current[i] != previous_[i];
            previous_ = std::move(current);
        }
        FrameRecord record{arrival, frame.SystemRelativeTime().count(), changed};
        std::lock_guard lock(gate_);
        frames_.push_back(record);
        total_.fetch_add(1);
        if (changed >= static_cast<std::uint32_t>(minPixels_)) lastEver_.store(arrival);
    }

    HWND window_;
    winrt::com_ptr<ID3D11Device> device_;
    winrt::com_ptr<ID3D11DeviceContext> context_;
    std::mutex& deviceGate_;
    int minPixels_;
    POINT origin_{};
    RECT region_{};
    Direct3D11CaptureFramePool pool_{nullptr};
    GraphicsCaptureSession session_{nullptr};
    winrt::event_token token_{};
    winrt::com_ptr<ID3D11Texture2D> staging_;
    UINT width_ = 0, height_ = 0;
    std::vector<std::uint32_t> previous_;
    std::mutex gate_;
    std::vector<FrameRecord> frames_;
    std::atomic<LONGLONG> lastEver_{0};
    std::atomic<std::uint64_t> total_{0};
};

struct Subject {
    std::string label;
    DWORD pid{};
    RECT region{};
    std::string pre, action, undo;
    HWND window{};
    std::unique_ptr<Watcher> watcher;
};

std::vector<std::string> split(const std::string& text, char separator)
{
    std::vector<std::string> parts;
    std::string item;
    std::istringstream stream(text);
    while (std::getline(stream, item, separator)) parts.push_back(item);
    if (!text.empty() && text.back() == separator) parts.emplace_back();
    return parts;
}

HWND findWindow(DWORD pid)
{
    struct Search { DWORD pid; HWND best; long area; } search{pid, nullptr, 0};
    EnumWindows([](HWND window, LPARAM parameter) -> BOOL {
        auto* state = reinterpret_cast<Search*>(parameter);
        DWORD owner = 0;
        GetWindowThreadProcessId(window, &owner);
        if (owner != state->pid || !IsWindowVisible(window) || GetWindow(window, GW_OWNER) != nullptr) return TRUE;
        RECT rect{};
        GetWindowRect(window, &rect);
        const long area = (rect.right - rect.left) * (rect.bottom - rect.top);
        const bool shown = IsIconic(window) || (rect.right - rect.left >= 300 && rect.bottom - rect.top >= 200);
        if (shown && (state->best == nullptr || area > state->area)) { state->best = window; state->area = area; }
        return TRUE;
    }, reinterpret_cast<LPARAM>(&search));
    return search.best;
}

void sendMouse(DWORD flags, int x, int y, int data = 0)
{
    INPUT input{};
    input.type = INPUT_MOUSE;
    input.mi.dwFlags = flags;
    input.mi.mouseData = static_cast<DWORD>(data);
    if (flags & MOUSEEVENTF_ABSOLUTE) {
        const int width = GetSystemMetrics(SM_CXSCREEN), height = GetSystemMetrics(SM_CYSCREEN);
        input.mi.dx = static_cast<LONG>(x * 65535.0 / (width - 1) + 0.5);
        input.mi.dy = static_cast<LONG>(y * 65535.0 / (height - 1) + 0.5);
    }
    SendInput(1, &input, sizeof(input));
}

void moveTo(int x, int y) { sendMouse(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE, x, y); }

void clickAt(int x, int y, bool right)
{
    INPUT inputs[2]{};
    for (auto& input : inputs) input.type = INPUT_MOUSE;
    inputs[0].mi.dwFlags = right ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_LEFTDOWN;
    inputs[1].mi.dwFlags = right ? MOUSEEVENTF_RIGHTUP : MOUSEEVENTF_LEFTUP;
    SendInput(2, inputs, sizeof(INPUT));
    (void)x; (void)y;
}

bool extendedKey(WORD vk) { return (vk >= VK_PRIOR && vk <= VK_DOWN) || vk == VK_INSERT || vk == VK_DELETE; }

void keyChord(const std::vector<WORD>& keys)
{
    std::vector<INPUT> inputs;
    for (WORD vk : keys) {
        INPUT input{}; input.type = INPUT_KEYBOARD; input.ki.wVk = vk; input.ki.wScan = static_cast<WORD>(MapVirtualKeyW(vk, MAPVK_VK_TO_VSC));
        input.ki.dwFlags = extendedKey(vk) ? KEYEVENTF_EXTENDEDKEY : 0;
        inputs.push_back(input);
    }
    for (auto it = keys.rbegin(); it != keys.rend(); ++it) {
        INPUT input{}; input.type = INPUT_KEYBOARD; input.ki.wVk = *it; input.ki.wScan = static_cast<WORD>(MapVirtualKeyW(*it, MAPVK_VK_TO_VSC));
        input.ki.dwFlags = KEYEVENTF_KEYUP | (extendedKey(*it) ? KEYEVENTF_EXTENDEDKEY : 0);
        inputs.push_back(input);
    }
    SendInput(static_cast<UINT>(inputs.size()), inputs.data(), sizeof(INPUT));
}

void typeText(const std::string& text)
{
    for (unsigned char character : text) {
        INPUT inputs[2]{};
        for (auto& input : inputs) { input.type = INPUT_KEYBOARD; input.ki.wScan = character; input.ki.dwFlags = KEYEVENTF_UNICODE; }
        inputs[1].ki.dwFlags |= KEYEVENTF_KEYUP;
        SendInput(2, inputs, sizeof(INPUT));
        Sleep(30);
    }
}

void bringForward(HWND window)
{
    if (IsIconic(window)) return;
    for (int attempt = 0; attempt < 3 && GetForegroundWindow() != window; ++attempt) {
        keybd_event(VK_MENU, 0, 0, 0); keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, 0);
        SetForegroundWindow(window);
        Sleep(120);
    }
}

void startProcess(const std::string& command)
{
    const auto split = command.find('?');
    const std::string path = command.substr(0, split);
    std::string line = "\"" + path + "\"" + (split == std::string::npos ? "" : " " + command.substr(split + 1));
    STARTUPINFOA startup{}; startup.cb = sizeof(startup);
    PROCESS_INFORMATION info{};
    if (CreateProcessA(nullptr, line.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &startup, &info)) { CloseHandle(info.hThread); CloseHandle(info.hProcess); }
}

/// Runs one action list; returns the time just before the first input call, or 0 when the list sent nothing.
LONGLONG runActions(Subject& subject, const std::string& script)
{
    LONGLONG first = 0;
    auto stamp = [&] { if (first == 0) first = nowTicks(); };
    for (const std::string& step : split(script, ';')) {
        if (step.empty()) continue;
        const auto colon = step.find(':');
        const std::string name = step.substr(0, colon), argument = colon == std::string::npos ? "" : step.substr(colon + 1);
        const auto numbers = split(argument, ',');
        auto number = [&](std::size_t index) { return index < numbers.size() ? std::atoi(numbers[index].c_str()) : 0; };
        if (name == "click" || name == "rclick") { stamp(); moveTo(number(0), number(1)); clickAt(number(0), number(1), name == "rclick"); }
        else if (name == "move") { stamp(); moveTo(number(0), number(1)); }
        else if (name == "key") {
            std::vector<WORD> keys;
            for (const std::string& key : split(argument, '+')) keys.push_back(static_cast<WORD>(std::strtol(key.c_str(), nullptr, 0)));
            stamp(); keyChord(keys);
        }
        else if (name == "type") { stamp(); typeText(argument); }
        else if (name == "wheel") {
            stamp();
            for (int i = 0; i < number(0); ++i) { sendMouse(MOUSEEVENTF_WHEEL, 0, 0, number(1)); Sleep(static_cast<DWORD>(std::max(1, number(2)))); }
        }
        else if (name == "wait") Sleep(static_cast<DWORD>(number(0)));
        else if (name == "min") { stamp(); ShowWindow(subject.window, SW_MINIMIZE); }
        else if (name == "restore") { stamp(); ShowWindow(subject.window, SW_RESTORE); }
        else if (name == "exec") { stamp(); startProcess(argument); }
        else if (name == "foreground") bringForward(subject.window);
        else std::fprintf(stderr, "unknown action %s\n", name.c_str());
    }
    return first;
}

/// Waits until no changed frame arrived for quietMs; gives up after limitMs. Returns false on giving up.
bool waitQuiet(Watcher& watcher, int quietMs, int limitMs, LONGLONG since)
{
    const LONGLONG began = nowTicks();
    for (;;) {
        Sleep(10);
        const LONGLONG now = nowTicks();
        const LONGLONG last = std::max<LONGLONG>(watcher.lastChange(), since);
        if (toMs(now - last) >= quietMs) return true;
        if (toMs(now - began) >= limitMs) return false;
    }
}

struct Trial {
    double firstMs = -1, firstSystemMs = -1, settledMs = -1, maxGapMs = 0, meanGapMs = 0, startMs = 0;
    int frames = 0;
};

Trial analyse(const std::vector<FrameRecord>& frames, LONGLONG start, int minPixels, int clusterMs, double offsetMs)
{
    Trial trial;
    trial.startMs = toMs(start);
    std::vector<const FrameRecord*> changed;
    for (const auto& frame : frames)
        if (frame.arrival >= start && frame.changed >= static_cast<std::uint32_t>(minPixels)) changed.push_back(&frame);
    if (changed.empty()) return trial;
    trial.firstMs = toMs(changed[0]->arrival - start);
    trial.firstSystemMs = static_cast<double>(changed[0]->system100ns) / 10000.0 - offsetMs - toMs(start);
    std::size_t last = 0;
    double gapSum = 0;
    for (std::size_t i = 1; i < changed.size(); ++i) {
        const double gap = toMs(changed[i]->arrival - changed[i - 1]->arrival);
        if (gap >= clusterMs) break;
        trial.maxGapMs = std::max(trial.maxGapMs, gap); gapSum += gap; last = i;
    }
    trial.frames = static_cast<int>(last + 1);
    trial.meanGapMs = last ? gapSum / static_cast<double>(last) : 0;
    trial.settledMs = toMs(changed[last]->arrival - start);
    return trial;
}

double percentile(std::vector<double> values, double fraction)
{
    if (values.empty()) return -1;
    std::sort(values.begin(), values.end());
    const double position = fraction * static_cast<double>(values.size() - 1);
    const auto low = static_cast<std::size_t>(position);
    const auto high = std::min(low + 1, values.size() - 1);
    return values[low] + (values[high] - values[low]) * (position - static_cast<double>(low));
}

struct Context {
    winrt::com_ptr<ID3D11Device> device;
    winrt::com_ptr<ID3D11DeviceContext> context;
    std::mutex gate;
};

bool createDevice(Context& context)
{
    for (D3D_DRIVER_TYPE type : {D3D_DRIVER_TYPE_HARDWARE, D3D_DRIVER_TYPE_WARP}) {
        context.device = nullptr; context.context = nullptr;
        if (SUCCEEDED(D3D11CreateDevice(nullptr, type, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0, D3D11_SDK_VERSION, context.device.put(), nullptr, context.context.put()))) {
            std::fprintf(stderr, "d3d device: %s\n", type == D3D_DRIVER_TYPE_HARDWARE ? "hardware" : "warp");
            if (auto multithread = context.context.try_as<ID3D11Multithread>()) multithread->SetMultithreadProtected(TRUE);
            return true;
        }
    }
    return false;
}

RECT parseRegion(const std::string& text)
{
    RECT rect{};
    const auto parts = split(text, ',');
    if (parts.size() == 4) {
        rect.left = std::atoi(parts[0].c_str()); rect.top = std::atoi(parts[1].c_str());
        rect.right = rect.left + std::atoi(parts[2].c_str()); rect.bottom = rect.top + std::atoi(parts[3].c_str());
    }
    return rect;
}

void writeRow(std::ofstream& csv, const Options& options, const std::string& label, int repeat, bool warm, const Trial& trial)
{
    char line[512];
    std::snprintf(line, sizeof(line), "%s,%s,%d,%d,%.2f,%.2f,%.2f,%d,%.2f,%.2f,%.3f\n", options.scenario.c_str(), label.c_str(), repeat, warm ? 1 : 0,
        trial.firstMs, trial.firstSystemMs, trial.settledMs, trial.frames, trial.maxGapMs, trial.meanGapMs, trial.startMs);
    csv << line;
    csv.flush();
    std::fputs(line, stdout);
}

void summarize(const Options& options, const std::vector<std::pair<std::string, std::vector<Trial>>>& results)
{
    for (const auto& [label, trials] : results) {
        std::vector<double> first, settled, gaps;
        int missed = 0;
        for (const auto& trial : trials) {
            if (trial.firstMs < 0) { ++missed; continue; }
            first.push_back(trial.firstMs); settled.push_back(trial.settledMs); gaps.push_back(trial.maxGapMs);
        }
        std::printf("SUMMARY %s %s n=%zu missed=%d first_median=%.1f first_p90=%.1f settled_median=%.1f settled_p90=%.1f maxgap_median=%.1f\n",
            options.scenario.c_str(), label.c_str(), trials.size(), missed, percentile(first, 0.5), percentile(first, 0.9),
            percentile(settled, 0.5), percentile(settled, 0.9), percentile(gaps, 0.5));
    }
}

int runSubjects(const Options& options, std::vector<Subject>& subjects, std::ofstream& csv)
{
    Context context;
    if (!createDevice(context)) { std::fprintf(stderr, "no d3d device\n"); return 2; }
    for (auto& subject : subjects) {
        subject.window = findWindow(subject.pid);
        if (!subject.window) { std::fprintf(stderr, "no window for %s\n", subject.label.c_str()); return 3; }
        subject.watcher = std::make_unique<Watcher>(subject.window, context.device, context.context, context.gate, subject.region, options.minPixels);
    }
    Sleep(800);
    std::vector<std::pair<std::string, std::vector<Trial>>> results;
    for (auto& subject : subjects) results.push_back({subject.label, {}});
    // The system relative time of a frame is the compositor's QPC based time of the frame; first_system_ms is measured with it.
    const double offsetMs = 0;
    for (int repeat = 0; repeat < options.repeats + options.warmup; ++repeat) {
        const bool warm = repeat < options.warmup;
        for (std::size_t index = 0; index < subjects.size(); ++index) {
            auto& subject = subjects[index];
            auto& watcher = *subject.watcher;
            bringForward(subject.window);
            runActions(subject, subject.pre);
            watcher.reset();
            waitQuiet(watcher, options.quietMs, 3000, nowTicks());
            watcher.reset();
            Sleep(50);
            const LONGLONG start = runActions(subject, subject.action);
            const LONGLONG began = nowTicks();
            while (toMs(nowTicks() - start) < options.maxMs) {
                Sleep(10);
                const LONGLONG last = watcher.lastChange();
                if (last != 0 && toMs(nowTicks() - last) >= options.clusterMs * 1.5 && toMs(nowTicks() - start) >= 250) break;
            }
            (void)began;
            const auto frames = watcher.frames();
            const Trial trial = analyse(frames, start, options.minPixels, options.clusterMs, offsetMs);
            writeRow(csv, options, subject.label, repeat, warm, trial);
            if (!warm) results[index].second.push_back(trial);
            runActions(subject, subject.undo);
            waitQuiet(watcher, options.quietMs, 4000, nowTicks());
        }
    }
    summarize(options, results);
    return 0;
}

int runLaunch(const Options& options, const std::string& spec, std::ofstream& csv)
{
    const auto parts = split(spec, '|');
    if (parts.size() < 2) { std::fprintf(stderr, "bad --launch\n"); return 1; }
    const std::string label = parts[0], exe = parts[1], arguments = parts.size() > 2 ? parts[2] : "";
    Context context;
    if (!createDevice(context)) { std::fprintf(stderr, "no d3d device\n"); return 2; }
    std::vector<std::pair<std::string, std::vector<Trial>>> results{{label, {}}};
    for (int repeat = 0; repeat < options.repeats + options.warmup; ++repeat) {
        const bool warm = repeat < options.warmup;
        std::string line = "\"" + exe + "\"" + (arguments.empty() ? "" : " " + arguments);
        STARTUPINFOA startup{}; startup.cb = sizeof(startup);
        PROCESS_INFORMATION info{};
        const LONGLONG start = nowTicks();
        if (!CreateProcessA(nullptr, line.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &startup, &info)) { std::fprintf(stderr, "cannot start\n"); return 4; }
        HWND window = nullptr;
        while (!window && toMs(nowTicks() - start) < 30000) { window = findWindow(info.dwProcessId); if (!window) Sleep(2); }
        Trial trial;
        trial.startMs = toMs(start);
        if (window) {
            trial.firstMs = toMs(nowTicks() - start);
            std::unique_ptr<Watcher> watcher;
            try { watcher = std::make_unique<Watcher>(window, context.device, context.context, context.gate, RECT{}, options.minPixels); } catch (const winrt::hresult_error& error) { std::fprintf(stderr, "capture failed %08x\n", static_cast<unsigned>(error.code())); }
            if (watcher) {
                const LONGLONG end = nowTicks() + static_cast<LONGLONG>(options.maxMs * g_frequency / 1000);
                while (nowTicks() < end) {
                    Sleep(20);
                    const LONGLONG last = watcher->lastChangeEver();
                    if (last != 0 && toMs(nowTicks() - last) >= options.quietMs) break;
                }
                const auto frames = watcher->frames();
                trial.frames = static_cast<int>(frames.size());
                LONGLONG lastChanged = 0, firstSeen = frames.empty() ? 0 : frames.front().arrival;
                for (const auto& frame : frames) if (frame.changed >= static_cast<std::uint32_t>(options.minPixels)) lastChanged = frame.arrival;
                trial.firstSystemMs = firstSeen ? toMs(firstSeen - start) : -1;
                trial.settledMs = lastChanged ? toMs(lastChanged - start) : -1;
            }
        }
        writeRow(csv, options, label, repeat, warm, trial);
        if (!warm) results[0].second.push_back(trial);
        if (window) PostMessageW(window, WM_CLOSE, 0, 0);
        if (WaitForSingleObject(info.hProcess, 8000) == WAIT_TIMEOUT) TerminateProcess(info.hProcess, 1);
        CloseHandle(info.hThread); CloseHandle(info.hProcess);
        Sleep(1500);
    }
    summarize(options, results);
    return 0;
}

}

int main(int argc, char** argv)
{
    QueryPerformanceFrequency(reinterpret_cast<LARGE_INTEGER*>(&g_frequency));
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    // The tool must not be starved by the load it is measuring under.
    SetPriorityClass(GetCurrentProcess(), HIGH_PRIORITY_CLASS);
    winrt::init_apartment(winrt::apartment_type::multi_threaded);
    if (!GraphicsCaptureSession::IsSupported()) { std::fprintf(stderr, "Windows.Graphics.Capture is not supported\n"); return 5; }
    Options options;
    std::vector<Subject> subjects;
    std::string launch;
    for (int i = 1; i < argc; ++i) {
        const std::string key = argv[i];
        auto next = [&]() -> std::string { return i + 1 < argc ? argv[++i] : ""; };
        if (key == "--scenario") options.scenario = next();
        else if (key == "--out") options.out = next();
        else if (key == "--repeats") options.repeats = std::atoi(next().c_str());
        else if (key == "--warmup") options.warmup = std::atoi(next().c_str());
        else if (key == "--quiet-ms") options.quietMs = std::atoi(next().c_str());
        else if (key == "--cluster-ms") options.clusterMs = std::atoi(next().c_str());
        else if (key == "--min-pixels") options.minPixels = std::atoi(next().c_str());
        else if (key == "--max-ms") options.maxMs = std::atoi(next().c_str());
        else if (key == "--launch") launch = next();
        else if (key == "--subject") {
            const auto fields = split(next(), '|');
            if (fields.size() < 5) { std::fprintf(stderr, "bad --subject\n"); return 1; }
            Subject subject;
            subject.label = fields[0]; subject.pid = static_cast<DWORD>(std::atoi(fields[1].c_str())); subject.region = parseRegion(fields[2]);
            subject.pre = fields[3]; subject.action = fields[4]; subject.undo = fields.size() > 5 ? fields[5] : "";
            subjects.push_back(std::move(subject));
        }
        else { std::fprintf(stderr, "unknown option %s\n", key.c_str()); return 1; }
    }
    if (options.out.empty() || (subjects.empty() && launch.empty())) { std::fprintf(stderr, "see the header of the source\n"); return 1; }
    std::ofstream csv(options.out, std::ios::app);
    if (csv.tellp() == 0) csv << "scenario,subject,repeat,warm,first_ms,first_system_ms,settled_ms,frames,max_gap_ms,mean_gap_ms,t0_qpc_ms\n";
    try {
        return launch.empty() ? runSubjects(options, subjects, csv) : runLaunch(options, launch, csv);
    } catch (const winrt::hresult_error& error) {
        std::fprintf(stderr, "failed %08x %ls\n", static_cast<unsigned>(error.code()), error.message().c_str());
        return 6;
    }
}
