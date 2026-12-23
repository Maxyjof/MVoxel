#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <mftransform.h>
#include <mferror.h>
#include <wincodec.h>
#include <wrl/client.h>
#include <algorithm>
#include <cstdint>
#include <cstdio>
#include <cwchar>
#include <string>
#include <vector>
#include "AudioDecode.h"
#include "AudioMux.h"

using Microsoft::WRL::ComPtr;

// 允许硬件 MFT 并不保证实际使用。检查写入器选中的视频编码器，不把转换器或 AAC 当作硬编。
static bool UsesHardwareEncoder(IMFSinkWriter* writer, DWORD stream)
{
    ComPtr<IMFSinkWriterEx> extended;
    if (FAILED(writer->QueryInterface(IID_PPV_ARGS(&extended)))) return false;
    for (DWORD index = 0; ; ++index)
    {
        GUID category{};
        ComPtr<IMFTransform> transform;
        if (FAILED(extended->GetTransformForStream(stream, index, &category, &transform))) return false;
        if (category != MFT_CATEGORY_VIDEO_ENCODER)
        {
            // 部分驱动未发布类别，此时以实际输出类型为准。
            ComPtr<IMFMediaType> type;
            GUID subtype{};
            if (FAILED(transform->GetOutputCurrentType(0, &type)) ||
                FAILED(type->GetGUID(MF_MT_SUBTYPE, &subtype)) || subtype != MFVideoFormat_H264) continue;
        }
        ComPtr<IMFAttributes> attributes;
        if (FAILED(transform->GetAttributes(&attributes))) return false;
        UINT32 length = 0;
        if (SUCCEEDED(attributes->GetStringLength(MFT_ENUM_HARDWARE_URL_Attribute, &length)) && length) return true;
        if (MFGetAttributeUINT32(attributes.Get(), MF_TRANSFORM_FLAGS_Attribute, 0) & MFT_ENUM_FLAG_HARDWARE) return true;
        if (!MFGetAttributeUINT32(attributes.Get(), MF_TRANSFORM_ASYNC, 0)) return false;
        // 硬件 MFT 必须异步运行。部分驱动仅在 IMFActivate 暴露硬件标记。
        // 此时要求有对应硬编，且没有同类型的异步软件编码器，否则按无法确认处理。
        MFT_REGISTER_TYPE_INFO out{MFMediaType_Video, MFVideoFormat_H264};
        auto count = [&](UINT32 flag) -> int
        {
            IMFActivate** items = nullptr;
            UINT32 size = 0;
            if (FAILED(MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, flag, nullptr, &out, &items, &size))) return -1;
            for (UINT32 i = 0; i < size; ++i) items[i]->Release();
            CoTaskMemFree(items);
            return static_cast<int>(size);
        };
        return count(MFT_ENUM_FLAG_HARDWARE) > 0 && count(MFT_ENUM_FLAG_ASYNCMFT) == 0;
    }
}

// 直接提供硬编通用的 NV12，避免 RGB 输入让写入器静默选择软件编码器。
// BT.709 有限范围，色度为四个像素的均值。先做整块求和，再舍入一次。
static void ToNv12(const BYTE* bgra, BYTE* y, UINT width, UINT height)
{
    BYTE* uv = y + width * height;
    for (UINT row = 0; row < height; row += 2)
    {
        for (UINT col = 0; col < width; col += 2)
        {
            int r = 0, g = 0, b = 0;
            for (UINT dy = 0; dy < 2; ++dy)
                for (UINT dx = 0; dx < 2; ++dx)
                {
                    const auto i = (row + dy) * width + col + dx;
                    const BYTE* p = bgra + 4 * i;
                    y[i] = static_cast<BYTE>(16 + ((2991 * p[2] + 10064 * p[1] + 1016 * p[0] + 8192) >> 14));
                    r += p[2]; g += p[1]; b += p[0];
                }
            *uv++ = static_cast<BYTE>((128 * 65536 + 32768 - 1649 * r - 5547 * g + 7196 * b) >> 16);
            *uv++ = static_cast<BYTE>((128 * 65536 + 32768 + 7196 * r - 6536 * g - 660 * b) >> 16);
        }
    }
}

static HRESULT SetColorSpace(IMFMediaType* type)
{
    HRESULT hr;
    if (FAILED(hr = type->SetUINT32(MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT709))) return hr;
    if (FAILED(hr = type->SetUINT32(MF_MT_VIDEO_PRIMARIES, MFVideoPrimaries_BT709))) return hr;
    if (FAILED(hr = type->SetUINT32(MF_MT_TRANSFER_FUNCTION, MFVideoTransFunc_709))) return hr;
    return type->SetUINT32(MF_MT_VIDEO_NOMINAL_RANGE, MFNominalRange_16_235);
}

static HRESULT Encode(const wchar_t* directory, const wchar_t* output, int start, int count, int fps,
                      bool hardware, const wchar_t* audioPath)
{
    AudioMux audio;
    std::vector<BYTE> bgra;
    ComPtr<IWICImagingFactory> imaging;
    HRESULT hr = CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER,
                                 IID_PPV_ARGS(&imaging));
    if (FAILED(hr)) return hr;
    ComPtr<IMFSinkWriter> writer;
    DWORD stream = 0;
    UINT width = 0, height = 0;
    for (int index = 0; index < count; ++index)
    {
        wchar_t filename[64];
        swprintf_s(filename, L"帧-%06d.png", start + index);
        const std::wstring path = std::wstring(directory) + L"\\" + filename;
        ComPtr<IWICBitmapDecoder> decoder;
        hr = imaging->CreateDecoderFromFilename(path.c_str(), nullptr, GENERIC_READ,
                                               WICDecodeMetadataCacheOnDemand, &decoder);
        if (FAILED(hr)) return hr;
        ComPtr<IWICBitmapFrameDecode> frame;
        if (FAILED(hr = decoder->GetFrame(0, &frame))) return hr;
        UINT frameWidth = 0, frameHeight = 0;
        if (FAILED(hr = frame->GetSize(&frameWidth, &frameHeight))) return hr;
        if (index == 0)
        {
            width = frameWidth; height = frameHeight;
            if (!width || !height || (width & 1) || (height & 1) ||
                static_cast<uint64_t>(width) * height * 4 > UINT32_MAX)
                return E_INVALIDARG;
            if (GetFileAttributesW(output) != INVALID_FILE_ATTRIBUTES) return HRESULT_FROM_WIN32(ERROR_FILE_EXISTS);
            ComPtr<IMFAttributes> options;
            if (FAILED(hr = MFCreateAttributes(&options, 1))) return hr;
            if (FAILED(hr = options->SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, hardware))) return hr;
            if (FAILED(hr = MFCreateSinkWriterFromURL(output, nullptr, options.Get(), &writer))) return hr;
            ComPtr<IMFMediaType> outType;
            if (FAILED(hr = MFCreateMediaType(&outType))) return hr;
            if (FAILED(hr = outType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video))) return hr;
            if (FAILED(hr = outType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_H264))) return hr;
            const uint64_t requestedBitrate = static_cast<uint64_t>(width) * height * fps / 5;
            const UINT32 bitrate = static_cast<UINT32>(std::clamp<uint64_t>(requestedBitrate, 1000000, 100000000));
            if (FAILED(hr = outType->SetUINT32(MF_MT_AVG_BITRATE, bitrate))) return hr;
            if (FAILED(hr = SetColorSpace(outType.Get()))) return hr;
            if (FAILED(hr = outType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive))) return hr;
            if (FAILED(hr = MFSetAttributeSize(outType.Get(), MF_MT_FRAME_SIZE, width, height))) return hr;
            if (FAILED(hr = MFSetAttributeRatio(outType.Get(), MF_MT_FRAME_RATE, fps, 1))) return hr;
            if (FAILED(hr = MFSetAttributeRatio(outType.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1))) return hr;
            if (FAILED(hr = writer->AddStream(outType.Get(), &stream))) return hr;
            ComPtr<IMFMediaType> inType;
            if (FAILED(hr = MFCreateMediaType(&inType))) return hr;
            if (FAILED(hr = inType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video))) return hr;
            if (FAILED(hr = inType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12))) return hr;
            if (FAILED(hr = inType->SetUINT32(MF_MT_DEFAULT_STRIDE, width))) return hr;
            if (FAILED(hr = SetColorSpace(inType.Get()))) return hr;
            if (FAILED(hr = inType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive))) return hr;
            if (FAILED(hr = MFSetAttributeSize(inType.Get(), MF_MT_FRAME_SIZE, width, height))) return hr;
            if (FAILED(hr = MFSetAttributeRatio(inType.Get(), MF_MT_FRAME_RATE, fps, 1))) return hr;
            if (FAILED(hr = MFSetAttributeRatio(inType.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1))) return hr;
            if (FAILED(hr = audio.Add(writer.Get(), audioPath, count, fps))) return hr;
            if (FAILED(hr = writer->SetInputMediaType(stream, inType.Get(), nullptr))) return hr;
            if (FAILED(hr = writer->BeginWriting())) return hr;
            if (hardware && !UsesHardwareEncoder(writer.Get(), stream)) return MF_E_TOPO_CODEC_NOT_FOUND;
            bgra.resize(width * height * 4);
        }
        if (frameWidth != width || frameHeight != height) return E_INVALIDARG;
        ComPtr<IWICFormatConverter> converter;
        if (FAILED(hr = imaging->CreateFormatConverter(&converter))) return hr;
        if (FAILED(hr = converter->Initialize(frame.Get(), GUID_WICPixelFormat32bppBGRA,
                                              WICBitmapDitherTypeNone, nullptr, 0, WICBitmapPaletteTypeCustom))) return hr;
        if (FAILED(hr = converter->CopyPixels(nullptr, width * 4, static_cast<UINT>(bgra.size()), bgra.data()))) return hr;
        const DWORD bytes = width * height * 3 / 2;
        ComPtr<IMFMediaBuffer> buffer;
        if (FAILED(hr = MFCreateMemoryBuffer(bytes, &buffer))) return hr;
        BYTE* pixels = nullptr;
        if (FAILED(hr = buffer->Lock(&pixels, nullptr, nullptr))) return hr;
        ToNv12(bgra.data(), pixels, width, height);
        if (FAILED(hr = buffer->Unlock())) return hr;
        if (FAILED(hr = buffer->SetCurrentLength(bytes))) return hr;
        ComPtr<IMFSample> sample;
        if (FAILED(hr = MFCreateSample(&sample))) return hr;
        if (FAILED(hr = sample->AddBuffer(buffer.Get()))) return hr;
        const LONGLONG time = static_cast<LONGLONG>(index) * 10000000 / fps;
        const LONGLONG next = static_cast<LONGLONG>(index + 1) * 10000000 / fps;
        if (FAILED(hr = sample->SetSampleTime(time))) return hr;
        if (FAILED(hr = sample->SetSampleDuration(next - time))) return hr;
        if (FAILED(hr = writer->WriteSample(stream, sample.Get()))) return hr;
        if (FAILED(hr = audio.WriteThrough(writer.Get(), index + 1, fps))) return hr;
    }
    return writer ? writer->Finalize() : E_INVALIDARG;
}

int wmain(int argc, wchar_t** argv)
{
    const bool decode = argc == 4 && wcscmp(argv[1], L"--decode") == 0;
    const bool hardware = argc >= 7 && wcscmp(argv[6], L"Hardware") == 0;
    long start = 0, count = 0, fps = 0;
    if (!decode)
    {
        if (argc < 6 || argc > 8 || (argc >= 7 && !hardware && wcscmp(argv[6], L"Software"))) return 2;
        wchar_t* end = nullptr;
        start = wcstol(argv[3], &end, 10); if (*end || start < 0) return 2;
        count = wcstol(argv[4], &end, 10); if (*end || count < 1 || count - 1 > INT_MAX - start) return 2;
        fps = wcstol(argv[5], &end, 10); if (*end || fps < 1 || fps > 240) return 2;
    }
    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    if (FAILED(hr)) return 3;
    hr = MFStartup(MF_VERSION);
    if (SUCCEEDED(hr))
    {
        try
        {
            hr = decode ? DecodeAudio(argv[2], argv[3]) :
                Encode(argv[1], argv[2], start, count, fps, hardware, argc == 8 ? argv[7] : nullptr);
        }
        catch (const std::bad_alloc&) { hr = E_OUTOFMEMORY; }
        MFShutdown();
    }
    CoUninitialize();
    if (FAILED(hr)) { fprintf(stderr, "Media Foundation error 0x%08lX\n", static_cast<unsigned long>(hr)); return 1; }
    return 0;
}
