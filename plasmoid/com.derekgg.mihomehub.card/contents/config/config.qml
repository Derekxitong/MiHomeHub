import QtQuick
import org.kde.plasma.configuration

// Plasma 靠这个文件列出「这张卡片有哪些配置页」。
// 没有它，右键菜单里只剩内置的「键盘快捷键」「关于」两页 —— configGeneral.qml 不会被加载。
ConfigModel {
    ConfigCategory {
        name: "设备"
        icon: "preferences-system"
        source: "configGeneral.qml"
    }
}
