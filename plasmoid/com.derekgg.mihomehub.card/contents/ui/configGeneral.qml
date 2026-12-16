import QtQuick
import QtQuick.Controls as QQC2
import QtQuick.Layouts
import org.kde.kirigami as Kirigami
import org.kde.plasma.plasmoid

Item {
    id: page

    // KConfigXT 约定：配置界面必须用 cfg_<entryName> 暴露给 Plasma，否则关掉对话框就丢。
    property alias cfg_panelType: typeBox.currentValue
    property alias cfg_deviceDids: store.list
    property alias cfg_columns: columnBox.value

    QtObject {
        id: store
        property var list: []
    }

    property var entries: []
    property var lights: [{ text: "（未选择）", value: "" }]
    property string status: "正在读取 MiHomeHub 的设备列表…"

    function selectedSet() {
        var s = {};
        var arr = store.list || [];
        for (var i = 0; i < arr.length; i++) s[arr[i]] = true;
        var legacy = Plasmoid.configuration.deviceDid || "";
        if (legacy.length > 0) s[legacy] = true;
        return s;
    }

    function applyChecked(did, isChecked) {
        var arr = (store.list || []).slice();
        var idx = arr.indexOf(did);
        if (isChecked && idx < 0) arr.push(did);
        if (!isChecked && idx >= 0) arr.splice(idx, 1);
        store.list = arr;
    }

    function selectLightCurrent() {
        var want = Plasmoid.configuration.lightDid || "";
        for (var i = 0; i < page.lights.length; i++) {
            if (page.lights[i].value === want) { lightBox.currentIndex = i; return; }
        }
        lightBox.currentIndex = 0;
    }

    function load() {
        var xhr = new XMLHttpRequest();
        xhr.open("GET", "http://127.0.0.1:8787/state");
        xhr.onreadystatechange = function () {
            if (xhr.readyState !== XMLHttpRequest.DONE) return;
            if (xhr.status !== 200) {
                page.status = "读不到设备列表：MiHomeHub 没在运行？";
                return;
            }
            var list = [];
            try { list = JSON.parse(xhr.responseText); }
            catch (e) { page.status = "设备列表返回内容无法解析"; return; }

            var picked = selectedSet();
            var items = [];
            for (var i = 0; i < list.length; i++) {
                var d = list[i];
                var prefix = d.roomName ? d.roomName + " · " : "";
                items.push({
                    did: d.did,
                    label: prefix + d.name + (d.isOnline ? "" : "（离线）"),
                    checked: picked[d.did] === true
                });
            }
            page.entries = items;

            var lightItems = [{ text: "（未选择）", value: "" }];
            for (var m = 0; m < list.length; m++) {
                var ld = list[m];
                if ((ld.model || "").toLowerCase().indexOf("light") < 0) continue;
                var lprefix = ld.roomName ? ld.roomName + " · " : "";
                lightItems.push({ text: lprefix + ld.name + (ld.isOnline ? "" : "（离线）"), value: ld.did });
            }
            page.lights = lightItems;
            selectLightCurrent();

            var count = 0;
            for (var k in picked) { if (picked[k]) count++; }
            page.status = items.length === 0
                ? "接口里还没有设备（先登录 MiHomeHub）"
                : (count > 0
                   ? "已选 " + count + " 台；改动点「应用」后生效"
                   : "勾选要显示在卡片上的设备（共 " + items.length + " 台）");
        };
        xhr.send();
    }

    Component.onCompleted: load()

    ColumnLayout {
        anchors.fill: parent
        spacing: Kirigami.Units.smallSpacing

        RowLayout {
            Layout.fillWidth: true
            QQC2.Label { text: "面板类型" }
            QQC2.ComboBox {
                id: typeBox
                Layout.fillWidth: true
                textRole: "text"
                valueRole: "value"
                model: [
                    { text: "设备网格", value: "device" },
                    { text: "空调面板", value: "ac" },
                    { text: "场景按钮", value: "scenes" },
                    { text: "媒体面板", value: "media" },
                    { text: "灯光面板", value: "light" }
                ]
            }
        }

        QQC2.Label {
            Layout.fillWidth: true
            visible: typeBox.currentValue === "ac"
            text: "空调面板控制 MiHomeHub 里当前选中的那台空调（设置 → 空调里可切换）。"
            font.pixelSize: 11
            opacity: 0.7
            wrapMode: Text.Wrap
        }

        QQC2.Label {
            Layout.fillWidth: true
            visible: typeBox.currentValue === "scenes"
            text: "场景按钮执行米家里的手动场景（自动化不会出现在这里）。"
            font.pixelSize: 11
            opacity: 0.7
            wrapMode: Text.Wrap
        }

        QQC2.Label {
            Layout.fillWidth: true
            visible: typeBox.currentValue === "media"
            text: "媒体面板控制小爱音箱的当前播放：上一首 / 播放暂停 / 下一首。"
            font.pixelSize: 11
            opacity: 0.7
            wrapMode: Text.Wrap
        }

        QQC2.Label {
            Layout.fillWidth: true
            visible: typeBox.currentValue === "light"
            text: "灯光面板控制下面选中的那盏灯：开关 + 亮度滑条。"
            font.pixelSize: 11
            opacity: 0.7
            wrapMode: Text.Wrap
        }

        QQC2.Label {
            Layout.fillWidth: true
            visible: typeBox.currentValue === "device" || typeBox.currentValue === "light"
            text: typeBox.currentValue === "light" ? "控制哪盏灯" : "显示的设备"
            font.weight: Font.DemiBold
        }

        QQC2.ComboBox {
            id: lightBox
            Layout.fillWidth: true
            visible: typeBox.currentValue === "light"
            model: page.lights
            textRole: "text"
            valueRole: "value"
        }

        QQC2.ScrollView {
            Layout.fillWidth: true
            Layout.fillHeight: true
            Layout.minimumHeight: 170
            visible: typeBox.currentValue === "device"
            clip: true

            ListView {
                id: listView
                model: page.entries
                clip: true
                spacing: 1

                delegate: QQC2.CheckBox {
                    width: listView.width
                    text: modelData.label
                    checked: modelData.checked
                    onToggled: {
                        page.applyChecked(modelData.did, checked);
                        page.status = "改动会在点「应用」后生效";
                    }
                }
            }
        }

        RowLayout {
            Layout.fillWidth: true
            visible: typeBox.currentValue === "device"
            QQC2.Label { text: "每行几台" }
            QQC2.SpinBox {
                id: columnBox
                from: 0
                to: 6
            }
            QQC2.Label { text: "（0 = 自动）"; opacity: 0.6; font.pixelSize: 11 }
            Item { Layout.fillWidth: true }
        }

        QQC2.Label {
            Layout.fillWidth: true
            visible: typeBox.currentValue === "device"
            text: page.status
            font.pixelSize: 11
            opacity: 0.75
            wrapMode: Text.Wrap
        }
    }

    // KConfigXT：灯光面板单独选灯（alias 必须写在 lightBox 声明之后，否则编译失败）
    property alias cfg_lightDid: lightBox.currentValue
}
