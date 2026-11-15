// Ultralytics 🚀 AGPL-3.0 License - https://ultralytics.com/license

#include "inference.h"

#include <vector>
#include <stdexcept>

#include "coco_names.hpp"
#include "yolo_postprocess.hpp"

namespace yolo
{
    namespace
    {

        std::vector<int64_t> MatShape(const cv::Mat& m)
        {
            std::vector<int64_t> shape;
            for (int i = 0; i < m.dims; ++i)
            {
                shape.push_back(m.size[i]);
            }
            return shape;
        }

    } // namespace

    Predictor::Predictor(const Config& config) : config_(config)
    {
        net_ = config_.model_bytes.empty() ? cv::dnn::readNetFromONNX(config_.model_path)
                                           : cv::dnn::readNetFromONNX(config_.model_bytes);
        config_.model_bytes.clear();
        config_.model_bytes.shrink_to_fit();
        if (config_.cuda)
        {
            net_.setPreferableBackend(cv::dnn::DNN_BACKEND_CUDA);
            net_.setPreferableTarget(cv::dnn::DNN_TARGET_CUDA);
        }
        else
        {
            net_.setPreferableBackend(cv::dnn::DNN_BACKEND_OPENCV);
#if CV_VERSION_MAJOR < 5
            net_.setPreferableTarget(cv::dnn::DNN_TARGET_CPU);
#endif
        }
        names_ = CocoNames(); // OpenCV cannot read class names from the ONNX metadata
        if (!config_.names.empty())
        {
            names_ = config_.names;
        }

        // OpenCV cannot read the task either; use the override or infer from output shapes.
        if (config_.task != Task::Unknown)
        {
            task_ = config_.task;
        }
        else
        {
            std::vector<float> zeros(3 * config_.imgsz * config_.imgsz, 0.0f);
            std::vector<cv::Mat> outputs = forward(zeros);
            std::vector<std::vector<int64_t>> shapes;
            for (const auto& m : outputs)
            {
                shapes.push_back(MatShape(m));
            }
            task_ =
                InferTask(shapes, 0); // label count unknown, so a grid 3D output defaults to detect
        }
    }

    std::vector<cv::Mat> Predictor::forward(const std::vector<float>& blob)
    {
        int sizes[4] = {1, 3, config_.imgsz, config_.imgsz};
        cv::Mat input(4, sizes, CV_32F, const_cast<float*>(blob.data()));
        net_.setInput(input);
        std::vector<cv::Mat> outputs;
        net_.forward(outputs, net_.getUnconnectedOutLayersNames());
        return outputs;
    }

    std::vector<Result> Predictor::predict(const cv::Mat& image, cv::Mat& semantic)
    {
        float scale = 1.0f;
        cv::Mat input = Preprocess(image, config_.imgsz, task_ == Task::Classify, scale);
        std::vector<float> blob = ToBlob(input, config_.imgsz);
        std::vector<cv::Mat> outputs = forward(blob);

        if (outputs.empty())
        {
            throw std::invalid_argument("YOLO model has no outputs");
        }
        int main_idx = 0;
        int aux_idx = -1;
        std::vector<std::vector<int64_t>> shapes(outputs.size());
        for (size_t i = 0; i < outputs.size(); ++i)
        {
            shapes[i] = MatShape(outputs[i]);
            if (outputs[i].dims == 4)
            {
                aux_idx = static_cast<int>(i);
            }
            else
            {
                main_idx = static_cast<int>(i);
            }
        }
        for (const auto& output : outputs)
        {
            if (output.empty() || output.type() != CV_32F || !output.isContinuous()
                || !cv::checkRange(output))
            {
                throw std::invalid_argument("YOLO requires contiguous FP32 output tensors");
            }
        }
        const float* data = reinterpret_cast<const float*>(outputs[main_idx].data);
        const std::vector<int64_t>& shp = shapes[main_idx];
        // 在共享后处理访问维度前验证模型布局，拒绝不兼容模型。
        if (task_ == Task::Classify)
        {
            if (shp.size() != 2 || shp[0] != 1 || shp[1] < 1)
            {
                throw std::invalid_argument("Expected classification output [1, classes]");
            }
        }
        else if (task_ == Task::Semantic)
        {
            if (shp.size() != 4 || shp[0] != 1 || shp[1] < 1 || shp[1] > 256)
            {
                throw std::invalid_argument("Expected semantic output [1, classes, height, width]");
            }
        }
        else
        {
            if (shp.size() != 3 || shp[0] != 1 || shp[1] < 1 || shp[2] < 1)
            {
                throw std::invalid_argument(
                    "Expected YOLO output [1, channels, anchors] or [1, detections, attributes]"
                );
            }
            const bool end2end = shp[1] > shp[2];
            const auto attributes = end2end ? shp[2] : shp[1];
            const int minimum = task_ == Task::Pose      ? (end2end ? 9 : 8)
                                : task_ == Task::Obb     ? (end2end ? 7 : 6)
                                : task_ == Task::Segment ? (end2end ? 7 : 6)
                                                         : (end2end ? 6 : 5);
            if (attributes < minimum)
            {
                throw std::invalid_argument(
                    "YOLO output has too few attributes for the selected task"
                );
            }
            if (task_ == Task::Segment && (aux_idx < 0 || shapes[aux_idx][0] != 1))
            {
                throw std::invalid_argument("Segmentation model requires a mask prototype output");
            }
            if (task_ == Task::Segment)
            {
                const auto coefficients = shapes[aux_idx][1];
                if ((end2end && attributes != 6 + coefficients)
                    || (!end2end && attributes < 5 + coefficients))
                {
                    throw std::invalid_argument(
                        "Segmentation coefficients do not match mask prototypes"
                    );
                }
            }
            if (task_ == Task::Pose && (attributes - (end2end ? 6 : 5)) % 3 != 0)
            {
                throw std::invalid_argument("Pose attributes must contain x/y/confidence triplets");
            }
        }

        switch (task_)
        {
            case Task::Detect:
                return PostprocessDetect(data, shp, scale, config_.conf, config_.iou);
            case Task::Pose:
                return PostprocessPose(data, shp, scale, config_.conf, config_.iou);
            case Task::Obb:
                return PostprocessObb(data, shp, scale, config_.conf, config_.iou);
            case Task::Classify:
            {
                auto results = PostprocessClassify(data, shp);
                results.erase(
                    std::remove_if(
                        results.begin(),
                        results.end(),
                        [&](const Result& result)
                        {
                            return result.confidence < config_.conf;
                        }
                    ),
                    results.end()
                );
                return results;
            }
            case Task::Segment:
            {
                if (aux_idx < 0)
                {
                    return {};
                }
                const float* pdata = reinterpret_cast<const float*>(outputs[aux_idx].data);
                return PostprocessSegment(
                    data,
                    shp,
                    pdata,
                    shapes[aux_idx],
                    scale,
                    config_.conf,
                    config_.iou,
                    config_.imgsz,
                    image.size()
                );
            }
            case Task::Semantic:
                PostprocessSemantic(data, shp, scale, config_.imgsz, image.size(), semantic);
                return {};
            default:
                return {};
        }
    }

} // namespace yolo
