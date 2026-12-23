#pragma once

#include <cstdio>
#include <cstring>
#include <memory>

// 仅接收混音器生成的标准 RIFF PCM，源素材先由编辑器统一采样、混音。
class AudioMux
{
    static constexpr DWORD Rate = 48000;
    static constexpr DWORD Block = 4;
    std::unique_ptr<FILE, decltype(&fclose)> file{nullptr, &fclose};
    DWORD stream = 0;
    LONGLONG written = 0;

    static LONGLONG Time(LONGLONG samples) { return samples * 10000000 / Rate; }
    static LONGLONG Samples(int frames, int fps) { return (static_cast<LONGLONG>(frames) * Rate + fps / 2) / fps; }

    static HRESULT AudioType(IMFMediaType* type, bool aac)
    {
        HRESULT hr;
        if (FAILED(hr = type->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Audio))) return hr;
        if (FAILED(hr = type->SetGUID(MF_MT_SUBTYPE, aac ? MFAudioFormat_AAC : MFAudioFormat_PCM))) return hr;
        if (FAILED(hr = type->SetUINT32(MF_MT_AUDIO_NUM_CHANNELS, 2))) return hr;
        if (FAILED(hr = type->SetUINT32(MF_MT_AUDIO_SAMPLES_PER_SECOND, Rate))) return hr;
        if (FAILED(hr = type->SetUINT32(MF_MT_AUDIO_BITS_PER_SAMPLE, 16))) return hr;
        if (FAILED(hr = type->SetUINT32(MF_MT_AUDIO_AVG_BYTES_PER_SECOND, aac ? 24000 : Rate * Block))) return hr;
        if (!aac) return type->SetUINT32(MF_MT_AUDIO_BLOCK_ALIGNMENT, Block);
        if (FAILED(hr = type->SetUINT32(MF_MT_AAC_PAYLOAD_TYPE, 0))) return hr;
        return type->SetUINT32(MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, 0x29);
    }

public:
    HRESULT Add(IMFSinkWriter* writer, const wchar_t* path, int count, int fps)
    {
        if (!path) return S_OK;
        FILE* pcm = nullptr;
        if (_wfopen_s(&pcm, path, L"rb") != 0) return HRESULT_FROM_WIN32(ERROR_OPEN_FAILED);
        file.reset(pcm);
        const LONGLONG bytes = Samples(count, fps) * Block;
        // Windows 为小端。混音器写出固定 44 字节头，拒绝少音轨、长度不符或截断的输入。
        DWORD header[11]{};
        if (bytes > UINT32_MAX - 36 || fread(header, 1, sizeof header, pcm) != sizeof header ||
            memcmp(header, "RIFF", 4) || header[1] != 36 + bytes || memcmp(header + 2, "WAVEfmt ", 8) ||
            header[4] != 16 || header[5] != (2u << 16 | 1u) || header[6] != Rate ||
            header[7] != Rate * Block || header[8] != (16u << 16 | Block) ||
            memcmp(header + 9, "data", 4) || header[10] != bytes) return HRESULT_FROM_WIN32(ERROR_INVALID_DATA);
        Microsoft::WRL::ComPtr<IMFMediaType> output, input;
        HRESULT hr;
        if (FAILED(hr = MFCreateMediaType(&output))) return hr;
        if (FAILED(hr = AudioType(output.Get(), true))) return hr;
        if (FAILED(hr = writer->AddStream(output.Get(), &stream))) return hr;
        if (FAILED(hr = MFCreateMediaType(&input))) return hr;
        if (FAILED(hr = AudioType(input.Get(), false))) return hr;
        return writer->SetInputMediaType(stream, input.Get(), nullptr);
    }

    // 每次根据累计画面帧数算绝对采样位置，避免非整除帧率逐帧舍入导致音画漂移。
    HRESULT WriteThrough(IMFSinkWriter* writer, int frames, int fps)
    {
        if (!file) return S_OK;
        const auto end = Samples(frames, fps);
        while (written < end)
        {
            const auto next = std::min(written + 1024, end);
            const DWORD size = static_cast<DWORD>(next - written) * Block;
            Microsoft::WRL::ComPtr<IMFMediaBuffer> buffer;
            Microsoft::WRL::ComPtr<IMFSample> sample;
            HRESULT hr;
            if (FAILED(hr = MFCreateMemoryBuffer(size, &buffer))) return hr;
            BYTE* data = nullptr;
            if (FAILED(hr = buffer->Lock(&data, nullptr, nullptr))) return hr;
            const auto read = fread(data, 1, size, file.get());
            if (FAILED(hr = buffer->Unlock())) return hr;
            if (read != size) return HRESULT_FROM_WIN32(ERROR_HANDLE_EOF);
            if (FAILED(hr = buffer->SetCurrentLength(size))) return hr;
            if (FAILED(hr = MFCreateSample(&sample))) return hr;
            if (FAILED(hr = sample->AddBuffer(buffer.Get()))) return hr;
            if (FAILED(hr = sample->SetSampleTime(Time(written)))) return hr;
            if (FAILED(hr = sample->SetSampleDuration(Time(next) - Time(written)))) return hr;
            if (FAILED(hr = writer->WriteSample(stream, sample.Get()))) return hr;
            written = next;
        }
        return S_OK;
    }
};
