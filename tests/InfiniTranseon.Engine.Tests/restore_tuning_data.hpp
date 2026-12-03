#pragma once

// The restore's shipped tuning values, read from background-restore.json (the file the app sends
// to the engine), so native tests run the restore exactly as the app configures it.

#include "infini/overlay/background_restore.hpp"

#include <cstdlib>
#include <fstream>
#include <iterator>
#include <regex>
#include <stdexcept>
#include <string>
#include <utility>
#include <vector>

[[nodiscard]] inline std::vector<std::pair<std::string, float>> restore_tuning_entries() {
    std::ifstream file(INFINI_BACKGROUND_RESTORE_JSON);
    const std::string text{std::istreambuf_iterator<char>(file), std::istreambuf_iterator<char>()};
    const std::regex entry(R"re("id"\s*:\s*"([A-Za-z]+)"\s*,\s*"value"\s*:\s*([-0-9.eE]+))re");
    std::vector<std::pair<std::string, float>> entries;
    for (auto match = std::sregex_iterator(text.begin(), text.end(), entry); match != std::sregex_iterator(); ++match)
        entries.emplace_back((*match)[1].str(), std::strtof((*match)[2].str().c_str(), nullptr));
    return entries;
}

[[nodiscard]] inline infini::overlay::restore_tuning shipped_restore_tuning() {
    const auto entries = restore_tuning_entries();
    std::vector<infini::overlay::restore_tuning_value> values;
    for (const auto& [id, value] : entries) values.push_back({id, value});
    const auto tuning = infini::overlay::make_restore_tuning(values);
    if (!tuning) throw std::runtime_error("background-restore.json does not name every restore tuning value once");
    return *tuning;
}
