"""本机机器人协议调试服务端；只记录产品类型，不执行运动控制。"""
import argparse
import json
import socket
import socketserver
import time
from datetime import datetime


class Handler(socketserver.StreamRequestHandler):
    def handle(self):
        """按换行读取单个客户端的产品识别报文，并输出校验后的关键字段。

        每行最多接收一兆字节；格式错误的报文只记录，不执行运动控制。
        客户端关闭、报文超限或套接字异常都会结束本次连接处理。
        """
        print(f"已连接 {self.client_address}", flush=True)
        try:
            while True:
                line = self.rfile.readline(1024 * 1024 + 1)
                if not line:
                    break
                if len(line) > 1024 * 1024 or not line.endswith(b"\n"):
                    print("报文超过上限或未正确分帧，关闭连接", flush=True)
                    break
                try:
                    message = json.loads(line.decode("utf-8"))
                    if message.get("type") != "product_recognized" or message.get("version") not in (1, 2):
                        print("忽略未知报文", flush=True)
                        continue
                    print(f"{datetime.now().isoformat(timespec='milliseconds')} "
                          f"类型={message['productType']} ID={message['productId']} "
                          f"run={message['runId']} seq={message['sequence']} "
                          f"面积={message['areaPx2']} 周长={message['perimeterPx']}", flush=True)
                    if message["version"] == 2:
                        self.reply(message)
                except (UnicodeError, ValueError, KeyError, TypeError) as error:
                    print(f"无效报文: {error}", flush=True)
        except (OSError, socket.error) as error:
            print(f"连接中断: {error}", flush=True)
        finally:
            print(f"已断开 {self.client_address}", flush=True)

    def reply(self, message):
        """模拟执行反馈；身份字段原样返回，不产生任何硬件动作。"""
        if options.result == "silent":
            return
        statuses = ["accepted", "executing", options.result]
        if options.result == "busy":
            statuses = ["busy"]
        for status in statuses:
            feedback = {
                "type": "robot_feedback",
                "version": 2,
                "runId": message["runId"],
                "sequence": message["sequence"],
                "itemId": message["itemId"],
                "status": status,
            }
            data = (json.dumps(feedback) + "\n").encode("utf-8")
            if options.split:
                self.connection.sendall(data[:11])
                time.sleep(0.02)
                self.connection.sendall(data[11:])
            else:
                self.connection.sendall(data)
            time.sleep(options.delay)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=5000)
    parser.add_argument("--result", choices=["completed", "failed", "busy", "silent"], default="completed")
    parser.add_argument("--delay", type=float, default=0.2)
    parser.add_argument("--split", action="store_true")
    options = parser.parse_args()
    if not 1 <= options.port <= 65535:
        parser.error("端口须为1～65535")
    if not 0 <= options.delay <= 600:
        parser.error("反馈间隔须为0～600秒")
    class Server(socketserver.ThreadingTCPServer):
        allow_reuse_address = True
        daemon_threads = True
    with Server((options.host, options.port), Handler) as server:
        print(f"模拟机器人监听 {options.host}:{options.port}，Ctrl+C 停止。只打印报文，不控制设备。", flush=True)
        try:
            server.serve_forever()
        except KeyboardInterrupt:
            pass
