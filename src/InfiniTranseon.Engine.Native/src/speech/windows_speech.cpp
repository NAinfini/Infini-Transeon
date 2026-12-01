#include <infini/speech/windows_speech.hpp>

#include <windows.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Foundation.Collections.h>
#include <winrt/Windows.Media.Core.h>
#include <winrt/Windows.Media.Playback.h>
#include <winrt/Windows.Media.SpeechSynthesis.h>
#include <winrt/Windows.Storage.Streams.h>
#include <winrt/base.h>

#include <utility>

namespace infini::speech
{
windows_speech::windows_speech()
    : worker_([this](const std::stop_token stop) { run(stop); })
{
}

windows_speech::~windows_speech() = default;

void windows_speech::speak(std::string text_utf8, std::string voice_id_utf8, completion done)
{
    {
        std::scoped_lock lock(gate_);
        queue_.push_back({std::move(text_utf8), std::move(voice_id_utf8), std::move(done)});
    }
    ready_.notify_one();
}

void windows_speech::run(const std::stop_token stop)
{
    using namespace winrt::Windows::Media::Core;
    using namespace winrt::Windows::Media::Playback;
    using namespace winrt::Windows::Media::SpeechSynthesis;
    const HRESULT apartment = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    const bool com_ready = SUCCEEDED(apartment) || apartment == RPC_E_CHANGED_MODE;
    {
        SpeechSynthesizer synthesizer{nullptr};
        MediaPlayer player{nullptr};
        while (true)
        {
            pending next;
            {
                std::unique_lock lock(gate_);
                if (!ready_.wait(lock, stop, [this] { return !queue_.empty(); })) break;
                next = std::move(queue_.front());
                queue_.pop_front();
            }
            std::string error_code;
            if (!com_ready)
            {
                error_code = "speech.comUnavailable";
            }
            else
            {
                try
                {
                    if (!synthesizer) synthesizer = SpeechSynthesizer();
                    if (!player) player = MediaPlayer();
                    VoiceInformation voice{nullptr};
                    if (!next.voice_id.empty())
                    {
                        const winrt::hstring id = winrt::to_hstring(next.voice_id);
                        for (const VoiceInformation& candidate : SpeechSynthesizer::AllVoices())
                        {
                            if (candidate.Id() == id)
                            {
                                voice = candidate;
                                break;
                            }
                        }
                    }
                    if (!next.voice_id.empty() && !voice)
                    {
                        error_code = "speech.voiceNotFound";
                    }
                    else
                    {
                        synthesizer.Voice(voice ? voice : SpeechSynthesizer::DefaultVoice());
                        const SpeechSynthesisStream stream = synthesizer.SynthesizeTextToStreamAsync(
                            winrt::to_hstring(next.text)).get();
                        player.Source(MediaSource::CreateFromStream(stream, stream.ContentType()));
                        player.Play();
                    }
                }
                catch (...)
                {
                    error_code = "speech.runtimeFailed";
                }
            }
            if (next.done) next.done(error_code);
        }
    }
    if (SUCCEEDED(apartment)) CoUninitialize();
}
}
