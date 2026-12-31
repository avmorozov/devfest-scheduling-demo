export function closeAlgorithmMenu(menu) {
    menu.hidePopover();
}

export function setScriptSetDialog(dialog, open) {
    if (open) {
        dialog.showModal();
    } else {
        dialog.close();
    }
}
