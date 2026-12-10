// Standalone Windows experiment; never install a cursor scheme.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <wrl/client.h>
#include <algorithm>
#include <array>
#include <cstdio>
#include <cstring>
#include <cwchar>
#include <fstream>
#include <stdexcept>
#include <vector>
using Microsoft::WRL::ComPtr;

constexpr int width = 520, height = 220;
constexpr int targetX = 100, targetY = 110;
int clickedX = -1, clickedY = -1;

void check(bool ok, const char* message) {
    if (!ok) throw std::runtime_error(message);
}

LRESULT CALLBACK fixture(HWND window, UINT message, WPARAM wp, LPARAM lp) {
    if (message == WM_LBUTTONDOWN) {
        clickedX = static_cast<short>(LOWORD(lp));
        clickedY = static_cast<short>(HIWORD(lp));
        return 0;
    }
    if (message == WM_PAINT) {
        PAINTSTRUCT paint{};
        HDC dc = BeginPaint(window, &paint);
        RECT left{0, 0, width/2, height}, right{width/2, 0, width, height};
        auto light = CreateSolidBrush(RGB(237, 241, 247));
        auto dark = CreateSolidBrush(RGB(29, 39, 55));
        FillRect(dc, &left, light); FillRect(dc, &right, dark);
        DeleteObject(light); DeleteObject(dark);
        SetBkMode(dc, TRANSPARENT);
        SetTextColor(dc, RGB(33, 47, 62));
        TextOutW(dc, 22, 24, L"Light window", 12);
        SetTextColor(dc, RGB(237, 241, 247));
        TextOutW(dc, width/2+22, 24, L"Dark window", 11);
        for (int x : {targetX, targetX + width/2}) {
            MoveToEx(dc, x - 18, targetY, nullptr); LineTo(dc, x + 19, targetY);
            MoveToEx(dc, x, targetY - 18, nullptr); LineTo(dc, x, targetY + 19);
        }
        EndPaint(window, &paint);
        return 0;
    }
    return DefWindowProcW(window, message, wp, lp);
}

void pump() {
    MSG message{};
    while (PeekMessageW(&message, nullptr, 0, 0, PM_REMOVE)) {
        TranslateMessage(&message); DispatchMessageW(&message);
    }
}

struct ModeCursor {
    bool active = false;
    void enter(const wchar_t* path) {
        HCURSOR cursor = LoadCursorFromFileW(path);
        check(cursor != nullptr, "LoadCursorFromFileW could not load the ANI");
        check(SetSystemCursor(cursor, 32512) != FALSE, "SetSystemCursor(OCR_NORMAL) failed");
        active = true;
    }
    void leave() {
        if (!active) return;
        check(SystemParametersInfoW(SPI_SETCURSORS, 0, nullptr, 0) != FALSE,
              "SPI_SETCURSORS could not reload the configured scheme");
        active = false;
    }
    ~ModeCursor() { if (active) SystemParametersInfoW(SPI_SETCURSORS, 0, nullptr, 0); }
};

struct Desktop {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<IDXGIOutputDuplication> duplication;
    ComPtr<ID3D11Texture2D> cpu;
    DXGI_OUTPUT_DESC output{};
    DXGI_OUTDUPL_POINTER_POSITION pointer{};
    DXGI_OUTDUPL_POINTER_SHAPE_INFO shape{};
    std::vector<BYTE> shapeBytes;
    std::vector<BYTE> crop = std::vector<BYTE>(width * height * 4);
    bool hasDesktop = false;

    Desktop() {
        check(SUCCEEDED(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, 0,
            nullptr, 0, D3D11_SDK_VERSION, &device, nullptr, &context)), "D3D11CreateDevice failed");
        ComPtr<IDXGIDevice> dxgi;
        ComPtr<IDXGIAdapter> adapter;
        ComPtr<IDXGIOutput> first;
        ComPtr<IDXGIOutput1> output1;
        check(SUCCEEDED(device.As(&dxgi)) && SUCCEEDED(dxgi->GetAdapter(&adapter)) &&
              SUCCEEDED(adapter->EnumOutputs(0, &first)) && SUCCEEDED(first->GetDesc(&output)) &&
              SUCCEEDED(first.As(&output1)), "Could not open the Desktop Duplication output");
        HRESULT result = output1->DuplicateOutput(device.Get(), &duplication);
        std::printf("DuplicateOutput: 0x%08lx\n", static_cast<unsigned long>(result));
        check(SUCCEEDED(result), "Desktop Duplication unavailable: cannot record a system cursor");
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = width; desc.Height = height; desc.MipLevels = 1; desc.ArraySize = 1;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM; desc.SampleDesc.Count = 1;
        desc.Usage = D3D11_USAGE_STAGING; desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        check(SUCCEEDED(device->CreateTexture2D(&desc, nullptr, &cpu)), "Could not create capture staging texture");
    }

    void read(POINT origin) {
        DXGI_OUTDUPL_FRAME_INFO info{};
        ComPtr<IDXGIResource> resource;
        HRESULT result = duplication->AcquireNextFrame(80, &info, &resource);
        if (result == DXGI_ERROR_WAIT_TIMEOUT) return;
        check(SUCCEEDED(result), "AcquireNextFrame failed");
        struct FrameRelease {
            IDXGIOutputDuplication* dup;
            ~FrameRelease() { dup->ReleaseFrame(); }
        } release{duplication.Get()};
        if (info.LastMouseUpdateTime.QuadPart) pointer = info.PointerPosition;
        if (info.PointerShapeBufferSize) {
            shapeBytes.resize(info.PointerShapeBufferSize);
            UINT length = 0;
            check(SUCCEEDED(duplication->GetFramePointerShape(
                static_cast<UINT>(shapeBytes.size()), shapeBytes.data(), &length, &shape)),
                "GetFramePointerShape failed");
        }
        if (!hasDesktop || info.LastPresentTime.QuadPart) {
            ComPtr<ID3D11Texture2D> image;
            check(SUCCEEDED(resource.As(&image)), "Missing desktop image");
            const UINT x = origin.x - output.DesktopCoordinates.left;
            const UINT y = origin.y - output.DesktopCoordinates.top;
            D3D11_BOX area{x, y, 0, x+width, y+height, 1};
            context->CopySubresourceRegion(cpu.Get(), 0, 0, 0, 0, image.Get(), 0, &area);
            D3D11_MAPPED_SUBRESOURCE mapped{};
            check(SUCCEEDED(context->Map(cpu.Get(), 0, D3D11_MAP_READ, 0, &mapped)), "Could not map desktop pixels");
            for (int row=0; row<height; row++)
                std::memcpy(crop.data()+row*width*4, static_cast<BYTE*>(mapped.pData)+row*mapped.RowPitch, width*4);
            context->Unmap(cpu.Get(), 0);
            hasDesktop = true;
        }
    }

    // Desktop Duplication supplies an independent system cursor when it is not already in the frame.
    // Composite only the OS-provided pixels, never the prototype asset. Save the separate shape too.
    void capture(POINT origin, const wchar_t* label, int frame) {
        read(origin);
        if (!hasDesktop) return;
        auto pixels = crop;
        if (pointer.Visible && !shapeBytes.empty()) {
            const int x0 = pointer.Position.x + output.DesktopCoordinates.left - origin.x;
            const int y0 = pointer.Position.y + output.DesktopCoordinates.top - origin.y;
            const bool monochrome = shape.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME;
            const UINT visibleHeight = monochrome ? shape.Height / 2 : shape.Height;
            for (UINT y=0; y<visibleHeight; y++) for (UINT x=0; x<shape.Width; x++) {
                const int cx=x0+static_cast<int>(x), cy=y0+static_cast<int>(y);
                if (cx<0 || cx>=width || cy<0 || cy>=height) continue;
                BYTE* dst=pixels.data()+(cy*width+cx)*4;
                if (monochrome) {
                    const int bit = 0x80 >> (x%8);
                    const BYTE andMask = shapeBytes[y*shape.Pitch+x/8] & bit ? 255 : 0;
                    const BYTE xorMask = shapeBytes[(y+visibleHeight)*shape.Pitch+x/8] & bit ? 255 : 0;
                    for (int c=0;c<3;c++) dst[c]=(dst[c]&andMask)^xorMask;
                } else if (shape.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MASKED_COLOR) {
                    const BYTE* src=shapeBytes.data()+y*shape.Pitch+x*4;
                    for (int c=0;c<3;c++) dst[c]=src[3] ? dst[c]^src[c] : src[c];
                } else if (shape.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_COLOR) {
                    const BYTE* src=shapeBytes.data()+y*shape.Pitch+x*4;
                    for (int c=0;c<3;c++) dst[c]=static_cast<BYTE>(std::min(255,src[c]+(dst[c]*(255-src[3])+127)/255));
                }
            }
        }
        wchar_t file[100]{};
        swprintf_s(file,L"%ls-%03d.ppm",label,frame);
        FILE* out=nullptr;
        _wfopen_s(&out,file,L"wb");
        check(out != nullptr, "Could not write capture");
        std::fprintf(out,"P6\n%d %d\n255\n",width,height);
        for (size_t i=0;i<pixels.size();i+=4) {
            std::fputc(pixels[i+2],out); std::fputc(pixels[i+1],out); std::fputc(pixels[i],out);
        }
        std::fclose(out);
        if (pointer.Visible && !shapeBytes.empty()) {
            swprintf_s(file,L"%ls-%03d.bgra",label,frame);
            _wfopen_s(&out,file,L"wb");
            check(out != nullptr, "Could not write cursor data");
            std::fwrite(shapeBytes.data(),1,shapeBytes.size(),out); std::fclose(out);
            POINT pos{};
            check(GetCursorPos(&pos)!=FALSE, "Could not get the capture hotspot");
            const int hotX = pos.x - pointer.Position.x - output.DesktopCoordinates.left;
            const int hotY = pos.y - pointer.Position.y - output.DesktopCoordinates.top;
            swprintf_s(file,L"%ls-%03d.meta",label,frame);
            _wfopen_s(&out,file,L"wb");
            check(out != nullptr, "Could not write cursor metadata");
            std::fprintf(out,"%u %u %u %u %d %d\n",shape.Type,shape.Width,shape.Height,shape.Pitch,hotX,hotY);
            std::fclose(out);
        }
    }
};

int wmain(int argc, wchar_t** argv) {
    if (argc != 2) { std::fputs("Pass an absolute path to the prototype .ani.\n",stderr); return 2; }
    try {
        const bool desknav = std::wcscmp(argv[1],L"--desknav")==0;
        auto tap = [](WORD key) {
            INPUT inputs[2]{};
            for (auto& input : inputs) { input.type=INPUT_KEYBOARD; input.ki.wVk=key; }
            inputs[1].ki.dwFlags=KEYEVENTF_KEYUP;
            check(SendInput(2,inputs,sizeof(INPUT))==2,"Could not send fixture key");
        };
        SetProcessDPIAware();
        Desktop desktop;
        const RECT bounds=desktop.output.DesktopCoordinates;
        check(bounds.right-bounds.left>width && bounds.bottom-bounds.top>height, "Desktop too small");
        POINT origin{bounds.left+70,bounds.top+70};
        WNDCLASSW klass{};
        klass.lpfnWndProc=fixture; klass.hInstance=GetModuleHandleW(nullptr);
        klass.hCursor=LoadCursorW(nullptr,IDC_ARROW); klass.lpszClassName=L"DesknavCursorProbe";
        check(RegisterClassW(&klass)!=0,"RegisterClassW failed");
        HWND hwnd=CreateWindowExW(WS_EX_TOPMOST,klass.lpszClassName,L"Cursor recording fixture",
            WS_POPUP|WS_VISIBLE,origin.x,origin.y,width,height,nullptr,nullptr,klass.hInstance,nullptr);
        check(hwnd!=nullptr,"CreateWindowExW failed");
        SetForegroundWindow(hwnd); UpdateWindow(hwnd); pump();
        check(GetForegroundWindow()==hwnd,"Fixture could not acquire foreground");
        check(SetCursorPos(origin.x+targetX-1,origin.y+targetY)!=FALSE,"Could not place pointer");
        // SetCursorPos can position the pointer without waking a suppressed runner cursor.
        const int left=GetSystemMetrics(SM_XVIRTUALSCREEN), top=GetSystemMetrics(SM_YVIRTUALSCREEN);
        const int w=GetSystemMetrics(SM_CXVIRTUALSCREEN), h=GetSystemMetrics(SM_CYVIRTUALSCREEN);
        INPUT move{};
        move.type=INPUT_MOUSE;
        move.mi.dx=MulDiv(origin.x+targetX-left,65536,w)+1;
        move.mi.dy=MulDiv(origin.y+targetY-top,65536,h)+1;
        move.mi.dwFlags=MOUSEEVENTF_MOVE|MOUSEEVENTF_ABSOLUTE|MOUSEEVENTF_VIRTUALDESK;
        check(SendInput(1,&move,sizeof(move))==1,"Could not send pointer input to wake the desktop cursor");
        Sleep(120);
        pump();
        check(SetCursorPos(origin.x+targetX,origin.y+targetY)!=FALSE,"Could not align fixture pointer");
        auto sample=[&](const wchar_t* name,int count) {
            for (int i=0;i<count;i++) { pump(); desktop.capture(origin,name,i); Sleep(40); }
            CURSORINFO cursor{sizeof(CURSORINFO)};
            check(GetCursorInfo(&cursor)!=FALSE,"Could not read current cursor metadata");
            std::printf("%ls: cursor handle %p, flags %lu; duplicated shape type %u, visible %d, bytes %zu\n",
                        name, static_cast<void*>(cursor.hCursor), cursor.flags, desktop.shape.Type,
                        desktop.pointer.Visible, desktop.shapeBytes.size());
        };
        sample(L"before",8);
        if (std::wcscmp(argv[1],L"--baseline")==0) {
            DestroyWindow(hwnd);
            return 0;
        }
        ModeCursor mode;
        POINT old{};
        check(GetCursorPos(&old)!=FALSE,"Could not read initial pointer position");
        auto waitForCursorChange = [&](const std::vector<BYTE>& previous, bool matching) {
            const auto deadline = GetTickCount64()+4000;
            do {
                pump();
                desktop.read(origin);
                if (desktop.pointer.Visible && ((desktop.shapeBytes==previous)==matching))
                    return;
            } while (GetTickCount64()<deadline);
            check(false, matching ? "Escape did not restore the configured cursor"
                                  : "Pointer mode did not install its animated outline");
        };
        auto hotspot = [](HCURSOR cursor) {
            ICONINFO info{};
            check(GetIconInfo(cursor,&info)!=0,"Could not inspect the fixture cursor");
            if (info.hbmColor) DeleteObject(info.hbmColor);
            if (info.hbmMask) DeleteObject(info.hbmMask);
            return POINT{static_cast<LONG>(info.xHotspot),static_cast<LONG>(info.yHotspot)};
        };
        auto samePoint = [](POINT a,POINT b) { return a.x==b.x && a.y==b.y; };
        POINT temporaryIBeam{};
        if (desknav) {
            const auto previousIBeam=hotspot(LoadCursor(nullptr,IDC_IBEAM));
            const auto copy=static_cast<HCURSOR>(CopyImage(LoadCursor(nullptr,IDC_ARROW),IMAGE_CURSOR,0,0,0));
            check(copy!=nullptr,"Could not make a fixture I-beam replacement");
            temporaryIBeam=hotspot(copy);
            check(!samePoint(temporaryIBeam,previousIBeam),"The fixture I-beam must be distinguishable");
            check(SetSystemCursor(copy,32513)!=0,"Could not install the fixture I-beam");
        }
        const auto normalShape=desktop.shapeBytes;
        check(!normalShape.empty(),"No baseline Windows cursor shape was captured");
        if (desknav) {
            tap(VK_CAPITAL);
            tap(VK_SPACE);
            waitForCursorChange(normalShape,false);
        } else {
            mode.enter(argv[1]);
        }
        POINT after{};
        check(GetCursorPos(&after)!=FALSE && old.x==after.x && old.y==after.y &&
            GetForegroundWindow()==hwnd,"Cursor swap moved the pointer or changed focus");
        sample(L"light",48);
        INPUT input[2]{};
        input[0].type=INPUT_MOUSE; input[0].mi.dwFlags=MOUSEEVENTF_LEFTDOWN;
        input[1].type=INPUT_MOUSE; input[1].mi.dwFlags=MOUSEEVENTF_LEFTUP;
        check(SendInput(2,input,sizeof(INPUT))==2,"Could not send fixture click");
        pump();
        check(clickedX==targetX && clickedY==targetY,"Click did not land on fixture crosshair");
        std::printf("Fixture click: (%d, %d)\n",clickedX,clickedY);
        check(SetCursorPos(origin.x+targetX+width/2,origin.y+targetY)!=FALSE,"Could not place pointer on dark panel");
        sample(L"dark",48);
        if (desknav) {
            tap(VK_ESCAPE);
            waitForCursorChange(normalShape,true);
            std::puts("Escape restored the configured cursor.");
            tap(VK_CAPITAL);
            tap(VK_SPACE);
            waitForCursorChange(normalShape,false);
            tap(VK_CAPITAL);
            waitForCursorChange(normalShape,true);
            std::puts("Caps Lock restored the configured cursor.");
            tap(VK_CAPITAL);
            tap(VK_SPACE);
            waitForCursorChange(normalShape,false);
            tap('F');
            waitForCursorChange(normalShape,true);
            std::puts("Hint entry restored the configured cursor.");
            tap(VK_ESCAPE);
            tap(VK_CAPITAL);
            tap(VK_SPACE);
            waitForCursorChange(normalShape,false);
            std::ofstream("stop-requested").put('1');
            waitForCursorChange(normalShape,true);
            std::puts("Orderly shutdown restored the configured cursor.");
            check(samePoint(temporaryIBeam,hotspot(LoadCursor(nullptr,IDC_IBEAM))),
                  "Restoring the normal arrow overwrote the temporary I-beam");
            std::puts("The temporary I-beam was not overwritten.");
        } else {
            mode.leave();
        }
        check(SetCursorPos(origin.x+targetX,origin.y+targetY)!=FALSE,"Could not return to baseline point");
        sample(L"restored",8);
        DestroyWindow(hwnd);
        return 0;
    } catch (const std::exception& e) {
        std::fprintf(stderr,"%s (Win32 last error: %lu)\n",e.what(),GetLastError());
        return 1;
    }
}
