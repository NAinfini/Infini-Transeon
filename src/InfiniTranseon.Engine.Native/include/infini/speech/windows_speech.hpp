#pragma once

#include <condition_variable>
#include <deque>
#include <functional>
#include <mutex>
#include <string>
#include <thread>

namespace infini::speech
{
/// Reads text aloud with Windows.Media.SpeechSynthesis (the OneCore voices) on its own MTA
/// thread. Each new line cuts off the one still playing.
class windows_speech final
{
public:
    /// Receives an empty string once playback started, or a stable error code.
    using completion = std::function<void(const std::string& error_code)>;

    windows_speech();
    ~windows_speech();
    windows_speech(const windows_speech&) = delete;
    windows_speech& operator=(const windows_speech&) = delete;

    /// Queues one line. An empty voice id uses the system default voice.
    void speak(std::string text_utf8, std::string voice_id_utf8, completion done);

private:
    struct pending final
    {
        std::string text;
        std::string voice_id;
        completion done;
    };

    void run(std::stop_token stop);

    std::mutex gate_;
    std::condition_variable_any ready_;
    std::deque<pending> queue_;
    std::jthread worker_;
};
}
