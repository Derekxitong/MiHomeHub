import QtQuick
import QtQuick.Controls as QQC2
import QtQuick.Layouts
import org.kde.plasma.plasmoid
import org.kde.kirigami as Kirigami

PlasmoidItem {
    id: root

    preferredRepresentation: fullRepresentation

    readonly property string apiBase: "http://127.0.0.1:8787"
    // 统一卡片尺寸：所有功能面板都占同一块 260×148；设备网格宽度同样固定 260，
    // 只有高度按行数增长（格子 72 见方，3 列正好 3*72+2*10 = 236，加两侧 24 内边距 = 260）。
    readonly property int cardWidth: 260
    readonly property int cardHeight: 148
    readonly property int cellSize: 72
    readonly property string panelType: Plasmoid.configuration.panelType || "device"

    property var allDevices: []
    property var ac: null
    property var scenes: []
    property var media: ({ title: "", subtitle: "", isPlaying: false })
    property bool sliderDirty: false
    property string lastError: ""

    function wantedDids() {
        var list = Plasmoid.configuration.deviceDids || [];
        var out = [];
        for (var i = 0; i < list.length; i++) out.push(list[i]);
        var legacy = Plasmoid.configuration.deviceDid || "";
        if (out.length === 0 && legacy.length > 0) out.push(legacy);
        return out;
    }

    readonly property var shown: {
        var dids = wantedDids();
        var byDid = {};
        for (var i = 0; i < allDevices.length; i++) byDid[allDevices[i].did] = allDevices[i];
        var out = [];
        for (var j = 0; j < dids.length; j++) {
            if (byDid[dids[j]]) out.push(byDid[dids[j]]);
        }
        return out;
    }

    readonly property int configuredColumns: Plasmoid.configuration.columns || 0
    readonly property int columns: configuredColumns > 0
                                 ? configuredColumns
                                 : Math.min(3, Math.max(1, shown.length))
    readonly property int rows: Math.max(1, Math.ceil(shown.length / columns))

    function get(path, cb) {
        var xhr = new XMLHttpRequest();
        xhr.open("GET", apiBase + path);
        xhr.onreadystatechange = function () {
            if (xhr.readyState !== XMLHttpRequest.DONE) return;
            if (xhr.status === 200) {
                lastError = "";
                try { cb(JSON.parse(xhr.responseText)); } catch (e) { lastError = "解析失败"; }
            } else {
                lastError = "MiHomeHub 没在运行？";
            }
        };
        xhr.send();
    }

    function post(path, cb) {
        var xhr = new XMLHttpRequest();
        xhr.open("POST", apiBase + path);
        xhr.onreadystatechange = function () {
            if (xhr.readyState === XMLHttpRequest.DONE && cb) cb(xhr.status);
        };
        xhr.send();
    }

    function refresh() {
        if (panelType === "ac") {
            get("/ac", function (d) { ac = d; });
        } else if (panelType === "scenes") {
            get("/scenes", function (d) { scenes = d; });
        } else if (panelType === "media") {
            get("/media", function (d) { media = d; });
        } else {
            get("/state", function (d) { allDevices = d; });
        }
    }

    function toggleDevice(did) { post("/device/" + encodeURIComponent(did) + "/toggle", refreshTimer.restart); }
    function acPower() { post("/ac/power", refreshTimer.restart); }
    function acTemp(delta) {
        if (!ac) return;
        var next = Math.max(ac.tempMin, Math.min(ac.tempMax, (ac.targetTemp || 26) + delta * (ac.tempStep || 1)));
        post("/ac/temp?value=" + next, refreshTimer.restart);
    }
    function runScene(id) { post("/scene/" + encodeURIComponent(id) + "/run"); }
    function mediaOp(op) { post("/media/" + op, refreshTimer.restart); }
    function setBrightness(did, value) {
        post("/device/" + encodeURIComponent(did) + "/brightness?value=" + Math.round(value), refreshTimer.restart);
    }
    // 灯光面板：配置里单独选的灯（lightDid），不再从设备网格的勾选里取第一台
    readonly property var lightDev: {
        var did = Plasmoid.configuration.lightDid || "";
        if (did.length === 0) return null;
        for (var i = 0; i < allDevices.length; i++) {
            if (allDevices[i].did === did) return allDevices[i];
        }
        return null;
    }

    function iconFor(model) {
        var m = (model || "").toLowerCase();
        if (m.indexOf("light") >= 0) return "\ud83d\udca1";
        if (m.indexOf("curtain") >= 0 || m.indexOf("window") >= 0) return "\ud83e\udd7f";
        if (m.indexOf("airpurifier") >= 0 || m.indexOf("fan") >= 0) return "\ud83c\udf00";
        if (m.indexOf("camera") >= 0 || m.indexOf("cateye") >= 0) return "\ud83d\udcf7";
        if (m.indexOf("air-conditioner") >= 0 || m.indexOf("acpartner") >= 0) return "\u2744\ufe0f";
        if (m.indexOf("speaker") >= 0 || m.indexOf("sound") >= 0) return "\ud83d\udd0a";
        if (m.indexOf("plug") >= 0 || m.indexOf("socket") >= 0 || m.indexOf("switch") >= 0) return "\ud83d\udd0c";
        if (m.indexOf("heater") >= 0) return "\ud83d\udebf";
        if (m.indexOf("sensor") >= 0 || m.indexOf("magnet") >= 0) return "\ud83d\udce1";
        if (m.indexOf("gateway") >= 0) return "\ud83d\ddc4\ufe0f";
        return "\ud83d\udce6";
    }

    Timer {
        id: refreshTimer
        interval: 3000
        running: true
        repeat: true
        triggeredOnStart: true
        onTriggered: root.refresh()
    }

    readonly property int panelWidth: cardWidth
    readonly property int panelHeight: {
        if (panelType === "device") {
            return shown.length === 0 ? cardHeight : rows * cellSize + (rows - 1) * 10 + 24;
        }
        return cardHeight;
    }

    fullRepresentation: Kirigami.ShadowedRectangle {
        id: panel
        radius: 14
        color: Qt.rgba(0.09, 0.09, 0.11, 0.86)
        border.width: 1
        border.color: Qt.rgba(1, 1, 1, 0.08)
        implicitWidth: root.panelWidth
        implicitHeight: root.panelHeight

        Item {
            anchors.fill: parent
            anchors.margins: 12

            // ─────────── 设备网格 ───────────
            Text {
                anchors.centerIn: parent
                visible: root.panelType === "device" && root.shown.length === 0
                width: parent.width
                horizontalAlignment: Text.AlignHCenter
                wrapMode: Text.Wrap
                text: root.lastError.length > 0 ? root.lastError : "右键卡片 → 配置，\n勾选要显示的设备"
                color: "#9ca3af"
                font.pixelSize: 12
            }

            Grid {
                anchors.centerIn: parent
                visible: root.panelType === "device" && root.shown.length > 0
                columns: root.columns
                spacing: 10

                Repeater {
                    model: root.shown
                    delegate: Kirigami.ShadowedRectangle {
                        id: cell
                        readonly property bool cellOn: modelData.isOn === true
                        readonly property bool cellOnline: modelData.isOnline === true
                        width: root.cellSize
                        height: root.cellSize
                        radius: 11
                        color: cell.cellOn ? Qt.rgba(0.16, 0.28, 0.46, 0.95) : Qt.rgba(0.16, 0.16, 0.18, 0.95)
                        border.width: 1
                        border.color: cell.cellOn ? Qt.rgba(0.45, 0.68, 1.0, 0.55) : Qt.rgba(1, 1, 1, 0.07)
                        MouseArea {
                            anchors.fill: parent
                            hoverEnabled: true
                            cursorShape: cell.cellOnline ? Qt.PointingHandCursor : Qt.ArrowCursor
                            onClicked: if (cell.cellOnline) root.toggleDevice(modelData.did)
                        }
                        Column {
                            anchors.centerIn: parent
                            width: parent.width - 12
                            spacing: 3
                            Text {
                                anchors.horizontalCenter: parent.horizontalCenter
                                text: root.iconFor(modelData.model)
                                font.pixelSize: 22
                                opacity: cell.cellOnline ? 1.0 : 0.4
                            }
                            Text {
                                width: parent.width
                                horizontalAlignment: Text.AlignHCenter
                                text: modelData.name || ""
                                color: cell.cellOnline ? "#f2f4f8" : "#7c8493"
                                font.pixelSize: 11
                                elide: Text.ElideRight
                                maximumLineCount: 1
                            }
                            Text {
                                width: parent.width
                                horizontalAlignment: Text.AlignHCenter
                                text: !cell.cellOnline ? "离线" : (cell.cellOn ? "开" : "关")
                                color: !cell.cellOnline ? "#6b7280" : (cell.cellOn ? "#f5b942" : "#8d94a3")
                                font.pixelSize: 10
                            }
                        }
                    }
                }
            }

            // ─────────── 空调面板 ───────────
            ColumnLayout {
                anchors.fill: parent
                visible: root.panelType === "ac"
                spacing: 4

                RowLayout {
                    Layout.fillWidth: true
                    spacing: 8
                    Text {
                        Layout.fillWidth: true
                        text: root.ac ? (root.ac.name || "空调") : "空调"
                        color: "#f2f4f8"
                        font.pixelSize: 13
                        font.weight: Font.DemiBold
                        elide: Text.ElideRight
                    }
                    Text {
                        text: root.ac ? (root.ac.isOnline ? (root.ac.isOn ? "运行中" : "已关") : "离线") : "—"
                        color: root.ac && root.ac.isOnline && root.ac.isOn ? "#f5b942" : "#8d94a3"
                        font.pixelSize: 11
                    }
                }

                RowLayout {
                    Layout.fillWidth: true
                    Layout.alignment: Qt.AlignHCenter
                    spacing: 14

                    Rectangle {
                        width: 34; height: 34; radius: 17
                        color: "#232329"
                        border.width: 1
                        border.color: Qt.rgba(1, 1, 1, 0.08)
                        Text { anchors.centerIn: parent; text: "−"; color: "#e5e7eb"; font.pixelSize: 20 }
                        MouseArea { anchors.fill: parent; cursorShape: Qt.PointingHandCursor; onClicked: root.acTemp(-1) }
                    }

                    Column {
                        spacing: 0
                        Text {
                            anchors.horizontalCenter: parent.horizontalCenter
                            text: root.ac ? Math.round(root.ac.targetTemp) + "°" : "--"
                            color: "#ffffff"
                            font.pixelSize: 30
                            font.weight: Font.Light
                        }
                        Text {
                            anchors.horizontalCenter: parent.horizontalCenter
                            text: root.ac && root.ac.isOn ? "目标温度" : "点击电源开机"
                            color: "#8d94a3"
                            font.pixelSize: 10
                        }
                    }

                    Rectangle {
                        width: 34; height: 34; radius: 17
                        color: "#232329"
                        border.width: 1
                        border.color: Qt.rgba(1, 1, 1, 0.08)
                        Text { anchors.centerIn: parent; text: "+"; color: "#e5e7eb"; font.pixelSize: 20 }
                        MouseArea { anchors.fill: parent; cursorShape: Qt.PointingHandCursor; onClicked: root.acTemp(1) }
                    }
                }

                Item { Layout.fillHeight: true }

                Rectangle {
                    Layout.fillWidth: true
                    height: 30
                    radius: 15
                    color: root.ac && root.ac.isOn ? Qt.rgba(0.20, 0.34, 0.56, 0.95) : Qt.rgba(0.16, 0.16, 0.18, 0.95)
                    border.width: 1
                    border.color: root.ac && root.ac.isOn ? Qt.rgba(0.45, 0.68, 1.0, 0.55) : Qt.rgba(1, 1, 1, 0.07)
                    Text {
                        anchors.centerIn: parent
                        text: root.ac && root.ac.isOn ? "关闭空调" : "打开空调"
                        color: root.ac && root.ac.isOnline ? "#f2f4f8" : "#7c8493"
                        font.pixelSize: 12
                    }
                    MouseArea {
                        anchors.fill: parent
                        cursorShape: root.ac && root.ac.isOnline ? Qt.PointingHandCursor : Qt.ArrowCursor
                        onClicked: if (root.ac && root.ac.isOnline) root.acPower()
                    }
                }
            }

            // ─────────── 媒体面板 ───────────
            ColumnLayout {
                anchors.fill: parent
                visible: root.panelType === "media"
                spacing: 4

                Text {
                    Layout.fillWidth: true
                    text: (root.media && root.media.title) ? root.media.title : "未在播放"
                    color: "#f2f4f8"
                    font.pixelSize: 13
                    font.weight: Font.DemiBold
                    elide: Text.ElideRight
                    maximumLineCount: 1
                }
                Text {
                    Layout.fillWidth: true
                    text: (root.media && root.media.subtitle && root.media.subtitle.length > 0)
                          ? root.media.subtitle
                          : (root.media && root.media.isPlaying ? "正在播放" : "已暂停")
                    color: "#8d94a3"
                    font.pixelSize: 11
                    elide: Text.ElideRight
                    maximumLineCount: 1
                }

                Item { Layout.fillHeight: true }

                RowLayout {
                    Layout.alignment: Qt.AlignHCenter
                    spacing: 14

                    Rectangle {
                        width: 34; height: 34; radius: 17
                        color: "#232329"
                        border.width: 1
                        border.color: Qt.rgba(1, 1, 1, 0.08)
                        Text { anchors.centerIn: parent; text: "⏮"; color: "#e5e7eb"; font.pixelSize: 14 }
                        MouseArea { anchors.fill: parent; cursorShape: Qt.PointingHandCursor; onClicked: root.mediaOp("prev") }
                    }

                    Rectangle {
                        width: 42; height: 42; radius: 21
                        color: (root.media && root.media.isPlaying) ? Qt.rgba(0.20, 0.34, 0.56, 0.95) : "#2a2a31"
                        border.width: 1
                        border.color: (root.media && root.media.isPlaying) ? Qt.rgba(0.45, 0.68, 1.0, 0.55) : Qt.rgba(1, 1, 1, 0.08)
                        Text {
                            anchors.centerIn: parent
                            text: (root.media && root.media.isPlaying) ? "⏸" : "▶"
                            color: "#ffffff"
                            font.pixelSize: 16
                        }
                        MouseArea { anchors.fill: parent; cursorShape: Qt.PointingHandCursor; onClicked: root.mediaOp("toggle") }
                    }

                    Rectangle {
                        width: 34; height: 34; radius: 17
                        color: "#232329"
                        border.width: 1
                        border.color: Qt.rgba(1, 1, 1, 0.08)
                        Text { anchors.centerIn: parent; text: "⏭"; color: "#e5e7eb"; font.pixelSize: 14 }
                        MouseArea { anchors.fill: parent; cursorShape: Qt.PointingHandCursor; onClicked: root.mediaOp("next") }
                    }
                }
            }

            // ─────────── 灯光面板 ───────────
            ColumnLayout {
                anchors.fill: parent
                visible: root.panelType === "light"
                spacing: 6

                RowLayout {
                    Layout.fillWidth: true
                    spacing: 8
                    Text {
                        Layout.fillWidth: true
                        text: root.lightDev ? (root.lightDev.name || "灯") : "未选择灯"
                        color: "#f2f4f8"
                        font.pixelSize: 13
                        font.weight: Font.DemiBold
                        elide: Text.ElideRight
                    }
                    Text {
                        text: root.lightDev
                              ? (root.lightDev.isOnline ? (root.lightDev.isOn ? "开" : "关") : "离线")
                              : ""
                        color: root.lightDev && root.lightDev.isOn ? "#f5b942" : "#8d94a3"
                        font.pixelSize: 11
                    }
                    Rectangle {
                        visible: root.lightDev !== null
                        width: 40; height: 22; radius: 11
                        color: root.lightDev && root.lightDev.isOn ? Qt.rgba(0.20, 0.34, 0.56, 0.95) : "#2a2a31"
                        border.width: 1
                        border.color: Qt.rgba(1, 1, 1, 0.08)
                        Rectangle {
                            x: (root.lightDev && root.lightDev.isOn) ? parent.width - width - 3 : 3
                            y: 3
                            width: 16; height: 16; radius: 8
                            color: "#e5e7eb"
                        }
                        MouseArea {
                            anchors.fill: parent
                            cursorShape: Qt.PointingHandCursor
                            onClicked: if (root.lightDev && root.lightDev.isOnline) root.toggleDevice(root.lightDev.did)
                        }
                    }
                }

                Text {
                    Layout.fillWidth: true
                    visible: root.lightDev === null
                    wrapMode: Text.Wrap
                    text: "右键卡片 → 配置，选一盏灯"
                    color: "#9ca3af"
                    font.pixelSize: 12
                }

                QQC2.Slider {
                    id: brightSlider
                    Layout.fillWidth: true
                    visible: root.lightDev !== null
                    from: 0
                    to: 100
                    stepSize: 1
                    value: root.lightDev ? (root.lightDev.brightness || 0) : 0
                    enabled: root.lightDev !== null && root.lightDev.isOnline
                    onMoved: root.sliderDirty = true
                    onPressedChanged: {
                        if (!pressed && root.sliderDirty && root.lightDev) {
                            root.sliderDirty = false;
                            root.setBrightness(root.lightDev.did, value);
                        }
                    }
                }

                Text {
                    Layout.fillWidth: true
                    visible: root.lightDev !== null
                    horizontalAlignment: Text.AlignRight
                    text: Math.round(brightSlider.value) + "%"
                    color: "#8d94a3"
                    font.pixelSize: 11
                }
            }

            // ─────────── 场景按钮 ───────────
            Text {
                anchors.centerIn: parent
                visible: root.panelType === "scenes" && root.scenes.length === 0
                width: parent.width
                horizontalAlignment: Text.AlignHCenter
                wrapMode: Text.Wrap
                text: root.lastError.length > 0 ? root.lastError : "没有可用场景"
                color: "#9ca3af"
                font.pixelSize: 12
            }

            QQC2.ScrollView {
                anchors.fill: parent
                visible: root.panelType === "scenes" && root.scenes.length > 0
                clip: true
                QQC2.ScrollBar.horizontal.policy: QQC2.ScrollBar.AlwaysOff

            Flow {
                width: 236
                spacing: 8

                Repeater {
                    model: root.scenes
                    delegate: Rectangle {
                        width: 112
                        height: 44
                        radius: 10
                        color: Qt.rgba(0.16, 0.16, 0.18, 0.95)
                        border.width: 1
                        border.color: Qt.rgba(1, 1, 1, 0.07)
                        Text {
                            anchors.centerIn: parent
                            width: parent.width - 12
                            horizontalAlignment: Text.AlignHCenter
                            text: modelData.name || ""
                            color: "#f2f4f8"
                            font.pixelSize: 12
                            elide: Text.ElideRight
                            maximumLineCount: 1
                        }
                        MouseArea {
                            anchors.fill: parent
                            hoverEnabled: true
                            cursorShape: Qt.PointingHandCursor
                            onClicked: root.runScene(modelData.id)
                        }
                    }
                }
            }
            }
        }
    }
}
