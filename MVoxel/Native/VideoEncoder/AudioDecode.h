#pragma once

#include <windows.h>
#include <mfapi.h>
#include <mferror.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <wrl/client.h>
#include <cstdint>

namespace MVoxelAudioDecode
{
    using Microsoft::WRL::ComPtr;
    constexpr DWORD Audio = MF_SOURCE_READER_FIRST_AUDIO_STREAM;

    struct PcmFormat
    {
        UINT32 channels = 0;
        UINT32 rate = 0;
        UINT32 bits = 0;
    };

    inline HRESULT ReadFormat(IMFSourceReader* reader, PcmFormat& format)
    {
        ComPtr<IMFMediaType> type;
        HRESULT hr = reader->GetCurrentMediaType(Audio, &type);
        if (FAILED(hr)) return hr;
        GUID subtype{};
        if (FAILED(hr = type->GetGUID(MF_MT_SUBTYPE, &subtype))) return hr;
        if (FAILED(hr = type->GetUINT32(MF_MT_AUDIO_NUM_CHANNELS, &format.channels))) return hr;
        if (FAILED(hr = type->GetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, &format.rate))) return hr;
        if (FAILED(hr = type->GetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, &format.bits))) return hr;
        if (subtype != MFAudioFormat_PCM || format.channels < 1 || format.channels > 2 ||
            format.rate < 8000 || format.rate > 384000 ||
            (format.bits != 16 && format.bits != 24 && format.bits != 32))
            return MF_E_INVALIDMEDIATYPE;
        return S_OK;
    }

    struct WaveHeader
    {
        char riff[4] = { 'R', 'I', 'F', 'F' };
        DWORD size = 36;
        char wave[4] = { 'W', 'A', 'V', 'E' };
        char fmt[4] = { 'f', 'm', 't', ' ' };
        DWORD formatSize = 16;
        WORD encoding = 1;
        WORD channels;
        DWORD rate;
        DWORD byteRate;
        WORD alignment;
        WORD bits = 16;
        char data[4] = { 'd', 'a', 't', 'a' };
        DWORD dataSize = 0;

        void SetFormat(const PcmFormat& format)
        {
            channels = static_cast<WORD>(format.channels);
            rate = format.rate;
            alignment = static_cast<WORD>(format.channels * 2);
            byteRate = rate * alignment;
        }
    };
    static_assert(sizeof(WaveHeader) == 44);

    inline HRESULT Write(HANDLE file, const void* data, DWORD bytes)
    {
        DWORD written = 0;
        if (!WriteFile(file, data, bytes, &written, nullptr)) return HRESULT_FROM_WIN32(GetLastError());
        return written == bytes ? S_OK : HRESULT_FROM_WIN32(ERROR_WRITE_FAULT);
    }

    // Media Foundation 的部分无损解码器保留 24/32 位整数。只取高 16 位，按块转换，
    // 不修改解码器持有的缓冲，也不把整首音乐加载进内存。
    inline HRESULT WritePcm(HANDLE file, const PcmFormat& format, const BYTE* data, DWORD bytes, DWORD& total)
    {
        const DWORD stride = format.bits / 8;
        if (bytes % (stride * format.channels)) return MF_E_INVALIDMEDIATYPE;
        const DWORD length = bytes / stride * 2;
        if (length > UINT32_MAX - 36 - total) return HRESULT_FROM_WIN32(ERROR_FILE_TOO_LARGE);
        if (stride == 2)
        {
            const HRESULT hr = Write(file, data, length);
            if (FAILED(hr)) return hr;
        }
        else
        {
            BYTE pcm[16384];
            while (bytes)
            {
                DWORD count = 0;
                while (bytes && count < sizeof(pcm))
                {
                    pcm[count++] = data[stride - 2];
                    pcm[count++] = data[stride - 1];
                    data += stride;
                    bytes -= stride;
                }
                const HRESULT hr = Write(file, pcm, count);
                if (FAILED(hr)) return hr;
            }
        }
        total += length;
        return S_OK;
    }

    inline HRESULT WriteWave(IMFSourceReader* reader, HANDLE file)
    {
        PcmFormat format;
        HRESULT hr = ReadFormat(reader, format);
        if (FAILED(hr)) return hr;
        WaveHeader header{};
        header.SetFormat(format);
        if (FAILED(hr = Write(file, &header, sizeof(header)))) return hr;

        for (;;)
        {
            DWORD flags = 0;
            ComPtr<IMFSample> sample;
            hr = reader->ReadSample(Audio, 0, nullptr, &flags, nullptr, &sample);
            if (FAILED(hr)) return hr;
            if (flags & MF_SOURCE_READERF_ERROR) return E_FAIL;
            if (flags & MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED)
            {
                if (FAILED(hr = ReadFormat(reader, format))) return hr;
                if (header.dataSize && (header.rate != format.rate || header.channels != format.channels))
                    return MF_E_INVALIDMEDIATYPE;
                header.SetFormat(format);
            }
            if (sample)
            {
                ComPtr<IMFMediaBuffer> buffer;
                if (FAILED(hr = sample->ConvertToContiguousBuffer(&buffer))) return hr;
                BYTE* data = nullptr;
                DWORD bytes = 0;
                if (FAILED(hr = buffer->Lock(&data, nullptr, &bytes))) return hr;
                hr = WritePcm(file, format, data, bytes, header.dataSize);
                const HRESULT unlock = buffer->Unlock();
                if (FAILED(hr)) return hr;
                if (FAILED(unlock)) return unlock;
            }
            if (flags & MF_SOURCE_READERF_ENDOFSTREAM) break;
        }
        if (!header.dataSize) return HRESULT_FROM_WIN32(ERROR_INVALID_DATA);
        header.size += header.dataSize;
        if (!SetFilePointerEx(file, LARGE_INTEGER{}, nullptr, FILE_BEGIN)) return HRESULT_FROM_WIN32(GetLastError());
        return Write(file, &header, sizeof(header));
    }
}

// 调用方已初始化 COM 和 Media Foundation，输入为文件路径，输出为独占新建的临时 WAV。
static HRESULT DecodeAudio(const wchar_t* input, const wchar_t* output)
{
    using namespace MVoxelAudioDecode;
    if (!input || !*input || !output || !*output) return E_INVALIDARG;
    const DWORD attributes = GetFileAttributesW(input);
    if (attributes == INVALID_FILE_ATTRIBUTES) return HRESULT_FROM_WIN32(GetLastError());
    if (attributes & FILE_ATTRIBUTE_DIRECTORY) return E_INVALIDARG;
    ComPtr<IMFSourceReader> reader;
    HRESULT hr = MFCreateSourceReaderFromURL(input, nullptr, &reader);
    if (FAILED(hr)) return hr;
    if (FAILED(hr = reader->SetStreamSelection(MF_SOURCE_READER_ALL_STREAMS, FALSE))) return hr;
    if (FAILED(hr = reader->SetStreamSelection(Audio, TRUE))) return hr;
    ComPtr<IMFMediaType> pcm;
    if (FAILED(hr = MFCreateMediaType(&pcm))) return hr;
    if (FAILED(hr = pcm->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio))) return hr;
    if (FAILED(hr = pcm->SetGUID(MF_MT_SUBTYPE, MFAudioFormat_PCM))) return hr;
    if (FAILED(hr = reader->SetCurrentMediaType(Audio, nullptr, pcm.Get()))) return hr;

    HANDLE file = CreateFileW(output, GENERIC_WRITE | DELETE, 0, nullptr, CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return HRESULT_FROM_WIN32(GetLastError());
    hr = WriteWave(reader.Get(), file);
    if (FAILED(hr))
    {
        FILE_DISPOSITION_INFO dispose{ TRUE };
        SetFileInformationByHandle(file, FileDispositionInfo, &dispose, sizeof(dispose));
    }
    if (!CloseHandle(file) && SUCCEEDED(hr)) return HRESULT_FROM_WIN32(GetLastError());
    return hr;
}
