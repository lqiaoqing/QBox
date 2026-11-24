#pragma once

#include <algorithm>
#include <opencv2/imgproc.hpp>
#include "DbNet.h"
#include "OcrUtils.h"

namespace qbox {

inline int CountCoveredInk(const cv::Mat &ink, const std::vector<TextBox> &boxes) {
    cv::Mat covered = cv::Mat::zeros(ink.size(), CV_8UC1);
    for (const auto &box : boxes)
        cv::fillConvexPoly(covered, box.boxPoint, cv::Scalar(255));
    cv::bitwise_and(covered, ink, covered);
    return cv::countNonZero(covered);
}

inline std::vector<TextBox> ImproveDetection(DbNet &detector, cv::Mat &src,
    const cv::Rect &original, ScaleParam &scale, float score, float threshold, float unclip,
    std::vector<TextBox> boxes) {
    const int initialWidth = scale.dstWidth;
    const int nextWidth = (std::min)(original.width, (initialWidth * 5 + 384) / 768 * 256);
    if (nextWidth + 2 * original.x <= initialWidth) return boxes;

    cv::Mat ink = cv::Mat::zeros(src.size(), CV_8UC1);
    cv::Mat lightness;
    cv::cvtColor(src(original), lightness, cv::COLOR_BGR2GRAY);
    cv::threshold(lightness, ink(original), 159, 255, cv::THRESH_BINARY_INV);
    const int inkCount = cv::countNonZero(ink);
    const int covered = CountCoveredInk(ink, boxes);

    // 一行拆成许多段或有明显未覆盖的字迹时，再检测一遍。识字只处理选中的框。
    int rows = 0;
    bool inRow = false;
    for (int y = original.y; y < original.y + original.height; ++y) {
        const bool hasInk = cv::countNonZero(ink.row(y)) >= (std::max)(3, original.width / 128);
        if (hasInk && !inRow) ++rows;
        inRow = hasInk;
    }
    if (inkCount == 0 || (covered >= inkCount * 0.98 && boxes.size() <= static_cast<size_t>(rows)))
        return boxes;

    auto larger = getScaleParam(src, nextWidth + 2 * original.x);
    auto alternative = detector.getTextBoxes(src, larger, score, threshold, unclip);
    const int alternativeCovered = CountCoveredInk(ink, alternative);
    if (!alternative.empty() && (alternativeCovered > covered + inkCount * 0.008 ||
        (alternative.size() < boxes.size() && alternativeCovered >= covered - inkCount * 0.004))) {
        scale = larger;
        return alternative;
    }
    return boxes;
}

} // namespace qbox
