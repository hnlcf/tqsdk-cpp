#include "tqsdk/base/pch.h"

#include "tqsdk/base/util/audit.h"

#include <filesystem>
#include <fstream>

using namespace tqsdk;

TEST(AuditLog, WritesJsonlAndRedactsTokenQuery) {
    const auto      path = std::filesystem::temp_directory_path() /
                           ("tqsdk_audit_" + std::to_string(::getpid()) + ".log");
    std::error_code ec;
    std::filesystem::remove(path, ec);

    {
        audit::Options options;
        options.enabled = true;
        options.file    = path.string();
        audit::Log log(options);
        ASSERT_TRUE(log.enabled());
        log.record("order", "POST", "/order?token=secret-token&account=A", 200, "127.0.0.1:1");
    }

    std::ifstream input(path);
    ASSERT_TRUE(input.good());
    std::string line;
    ASSERT_TRUE(std::getline(input, line));
    EXPECT_EQ(line.find("secret-token"), std::string::npos);
    const auto row = nlohmann::json::parse(line);
    EXPECT_EQ(row["event"], "order");
    EXPECT_EQ(row["method"], "POST");
    EXPECT_EQ(row["status"], 200);
    EXPECT_NE(row["target"].get<std::string>().find("***"), std::string::npos);

    std::filesystem::remove(path, ec);
}

TEST(AuditLog, RecordDetailParsesJsonAndRedactsNestedSecrets) {
    const auto      path = std::filesystem::temp_directory_path() /
                           ("tqsdk_audit_detail_" + std::to_string(::getpid()) + ".log");
    std::error_code ec;
    std::filesystem::remove(path, ec);

    {
        audit::Options options;
        options.enabled = true;
        options.file    = path.string();
        audit::Log log(options);
        ASSERT_TRUE(log.enabled());
        log.record_detail("transfer.submit",
                          "POST",
                          "/transfer?account=A&access_token=url-secret",
                          200,
                          "127.0.0.1:2",
                          R"({"account":"A","amount":1000,"password":"plain-secret",)"
                          R"("nested":{"token":"nested-secret"},"idempotency_key":"k-1"})");
    }

    std::ifstream input(path);
    ASSERT_TRUE(input.good());
    std::string line;
    ASSERT_TRUE(std::getline(input, line));
    EXPECT_EQ(line.find("plain-secret"), std::string::npos);
    EXPECT_EQ(line.find("nested-secret"), std::string::npos);
    EXPECT_EQ(line.find("url-secret"), std::string::npos);
    const auto row = nlohmann::json::parse(line);
    EXPECT_EQ(row["event"], "transfer.submit");
    EXPECT_EQ(row["detail"]["account"], "A");
    EXPECT_EQ(row["detail"]["amount"], 1000);
    EXPECT_EQ(row["detail"]["idempotency_key"], "k-1");
    EXPECT_EQ(row["detail"]["password"], "***");
    EXPECT_EQ(row["detail"]["nested"]["token"], "***");

    std::filesystem::remove(path, ec);
}
