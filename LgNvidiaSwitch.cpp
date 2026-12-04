#include <cstring>
#include <iomanip>
#include <iostream>
#include <string>
#include <vector>
#include "nvapi.h"

static bool Check(NvAPI_Status status, const char* operation)
{
    if (status == NVAPI_OK) return true;
    NvAPI_ShortString message = {};
    NvAPI_GetErrorMessage(status, message);
    std::cerr << operation << ": " << message << " (" << status << ")\n";
    return false;
}

struct NvapiSession
{
    ~NvapiSession() { Check(NvAPI_Unload(), "NvAPI_Unload"); }
};

struct Display
{
    std::string name;
    NvPhysicalGpuHandle gpu = nullptr;
    NvU32 output = 0;
};

static std::string MonitorName(const NV_EDID& edid)
{
    for (int offset = 54; offset <= 108; offset += 18) {
        const auto* descriptor = edid.EDID_Data + offset;
        if (descriptor[0] || descriptor[1] || descriptor[2] || descriptor[3] != 0xFC) continue;
        std::string name;
        for (int i = 5; i < 18 && descriptor[i] >= 32 && descriptor[i] <= 126; ++i)
            name += static_cast<char>(descriptor[i]);
        const auto last = name.find_last_not_of(' ');
        return last == std::string::npos ? std::string() : name.substr(0, last + 1);
    }
    return {};
}

static bool SendInput(const Display& display, NvU8 value)
{
    constexpr NvU8 device = 0x6E;
    // The alternate host byte is part of the DDC/CI packet, not the I2C device address.
    NvU8 packet[] = {0x50, 0x84, 0x03, 0xF4, 0, value, device};
    for (size_t i = 0; i < sizeof(packet) - 1; ++i) packet[6] ^= packet[i];
    NV_I2C_INFO request = {};
    request.version = NV_I2C_INFO_VER;
    request.displayMask = display.output;
    request.bIsDDCPort = 1;
    request.i2cDevAddress = device;
    request.pbData = packet;
    request.cbSize = sizeof(packet);
    request.i2cSpeed = NVAPI_I2C_SPEED_DEPRECATED;
    request.i2cSpeedKhz = NVAPI_I2C_SPEED_DEFAULT;
    return Check(NvAPI_I2CWrite(display.gpu, &request), "NVIDIA DDC/CI write");
}

static void Usage()
{
    std::cout << "LgNvidiaSwitch.exe --list\n"
              << "LgNvidiaSwitch.exe --display DISPLAY1 --input dp|hdmi1|hdmi2\n"
              << "Lists NVIDIA-driven displays by default. Input writes use LG VCP 0xF4.\n"
              << "Firmware support varies; keep the monitor controls available to switch back.\n";
}

int main(int argc, char** argv)
{
    const bool list = argc == 1 || (argc == 2 && std::strcmp(argv[1], "--list") == 0);
    std::string target;
    NvU8 value = 0;
    if (!list) {
        if (argc == 2 && std::strcmp(argv[1], "--help") == 0) { Usage(); return 0; }
        if (argc != 5 || std::strcmp(argv[1], "--display") != 0 || std::strcmp(argv[3], "--input") != 0) {
            Usage();
            return 1;
        }
        target = argv[2];
        if (std::strncmp(target.c_str(), "\\\\.\\", 4) == 0) target.erase(0, 4);
        const std::string input = argv[4];
        if (input == "dp") value = 0xD0;
        else if (input == "hdmi1") value = 0x90;
        else if (input == "hdmi2") value = 0x91;
        else { std::cerr << "Invalid input: " << input << '\n'; Usage(); return 1; }
    }

    if (!Check(NvAPI_Initialize(), "NvAPI_Initialize")) return 2;
    const NvapiSession session;
    std::vector<Display> displays;
    for (NvU32 index = 0;; ++index) {
        NvDisplayHandle handle = nullptr;
        const auto status = NvAPI_EnumNvidiaDisplayHandle(index, &handle);
        if (status == NVAPI_END_ENUMERATION) break;
        if (!Check(status, "NvAPI_EnumNvidiaDisplayHandle")) return 2;
        NvAPI_ShortString name = {};
        if (!Check(NvAPI_GetAssociatedNvidiaDisplayName(handle, name), "Read display ID")) return 2;
        Display display;
        display.name = name;
        if (display.name.compare(0, 4, "\\\\.\\") == 0) display.name.erase(0, 4);
        if (!list && _stricmp(display.name.c_str(), target.c_str()) != 0) continue;

        NvPhysicalGpuHandle gpus[NVAPI_MAX_PHYSICAL_GPUS] = {};
        NvU32 count = 0;
        if (!Check(NvAPI_GetPhysicalGPUsFromDisplay(handle, gpus, &count), "Read display GPU") ||
            !Check(NvAPI_GetAssociatedDisplayOutputId(handle, &display.output), "Read display output")) return 2;
        if (count != 1 || !display.output || (display.output & (display.output - 1))) {
            std::cerr << display.name << ": cannot resolve a single NVIDIA GPU and output.\n";
            return 2;
        }
        display.gpu = gpus[0];
        displays.push_back(display);
    }

    if (displays.empty() || (!list && displays.size() != 1)) {
        std::cerr << (list ? "No NVIDIA-driven displays found." :
            "The requested display is not uniquely available through NVIDIA. Run --list.") << '\n';
        return 2;
    }

    bool readFailed = false;
    for (const auto& display : displays) {
        NV_EDID edid = {};
        edid.version = NV_EDID_VER;
        if (!Check(NvAPI_GPU_GetEDID(display.gpu, display.output, &edid), "Read monitor EDID") || edid.sizeofEDID < 128) {
            std::cerr << display.name << ": monitor identity unavailable.\n";
            readFailed = true;
            continue;
        }
        const bool lg = edid.EDID_Data[8] == 0x1E && edid.EDID_Data[9] == 0x6D; // LG's GSM manufacturer ID.
        const unsigned product = edid.EDID_Data[10] | (edid.EDID_Data[11] << 8);
        const auto name = MonitorName(edid);
        std::cout << display.name << "  " << (name.empty() ? "(no EDID name)" : name)
                  << (lg ? "  LG/GSM" : "  non-LG") << "  product=0x"
                  << std::hex << std::uppercase << std::setw(4) << std::setfill('0') << product << std::dec << '\n';
        if (list) continue;
        if (!lg) { std::cerr << "Refusing to send the proprietary command to a non-LG display.\n"; return 2; }
        if (!SendInput(display, value)) return 3;
        std::cout << "Command sent. The input change is unverified; check which picture appears.\n";
    }
    return readFailed ? 2 : 0;
}
