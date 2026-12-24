import { displayMessage } from '@modules/message-box';
import { displayPopup, hidePopup } from '@modules/popups';
import { displayLoader, hideLoader } from '@modules/loader';
import { displayIdentityCheck } from '@modules/identity-check';
import { refreshGalleryPage } from '@pages/gallery/gallery';
import { getFileChecksum } from '@utilities/files';

class UploadBox {
    constructor() {
        this.maxRetries = 5;
        this.retryDelay = 2000;
        this.chunk_size = 10 * 1024 * 1024;
    }

    init() {
        this.initializeDropZones();

        // Wedding: let the home screen and challenges open the camera or the photo picker directly.
        // Must be called straight from a tap, or iPhones refuse to open the picker.
        window.weddingOpenPicker = (mode) => {
            const input = $('form.file-uploader-form input.upload-input').first();
            if (input.length === 0) {
                return false;
            }
            if (mode === 'camera') {
                input.attr('accept', 'image/*,video/*');
                input.attr('capture', 'environment');
                input.removeAttr('multiple');
            } else {
                this.setGalleryMode(input);
            }
            this.weddingPicking = true;
            input[0].click();
            setTimeout(() => { this.weddingPicking = false; }, 500);
            return true;
        };
    }

    isIdentityRequired() {
        return $('form.file-uploader-form').attr('data-identity-required') === 'true';
    }

    isCollection() {
        return $('form.file-uploader-form').attr('data-gallery-type') === 'collection';
    }

    triggerSelector(event) {
        // Wedding: clicks bubbling up from window.weddingOpenPicker's input.click() are not new taps
        if (this.weddingPicking || (event && event.target && event.target.classList && event.target.classList.contains('upload-input'))) {
            return;
        }

        // Wedding: the big button asks "camera or library?" in the wedding look
        if (typeof window.weddingChooseSource === 'function') {
            window.weddingChooseSource();
            return;
        }

        if (this.isIdentityRequired()) {
            displayIdentityCheck(true, () => {
                this.triggerSelector(event);
            });
            return;
        }

        const zone = event.target.closest('fieldset.upload_drop');
        const input = $(zone.querySelector('input.upload-input'));

        const galleryId = input.attr('data-post-gallery-id');
        if (this.isCollection() && (galleryId === undefined || galleryId === '0')) {
            const collectionId = input.attr('data-post-collection-id');
            this.showGallerySelectorPopup(collectionId, (id) => {
                if (id !== undefined && id > 0) {
                    this.setGalleryId(input, id);
                }

                this.triggerSelector(event);
            });
        } else {
            if (input.data('post-allow-camera') === true) {
                this.showUploadMethodPopup(input);
            } else {
                this.setGalleryMode(input);
                input[0].click();
            }
        }
    }

    showUploadMethodPopup(input) {
        displayPopup({
            Title: localization.translate('Upload'),
            Message: localization.translate('Upload_Method'),
            Buttons: [
                {
                    Text: localization.translate('Gallery'),
                    Class: "btn-primary-2",
                    Callback: () => {
                        this.setGalleryMode(input);
                        input[0].click();
                        hidePopup();
                    }
                },
                {
                    Text: localization.translate('Camera'),
                    Class: "btn-primary-2",
                    Callback: () => {
                        this.setCameraMode(input);
                        input[0].click();
                        hidePopup();
                    }
                },
                {
                    Text: localization.translate('Close')
                }
            ]
        });
    }

    showGallerySelectorPopup(collectionId, callback) {
        $.ajax({
            url: '/Collection/Galleries',
            method: 'POST',
            data: {
                collectionId: collectionId
            }
        })
            .done(collection => {
                if (collection.items) {
                    displayPopup({
                        Title: localization.translate('Gallery_Selection'),
                        FooterHtml: `
                            <div class="row pb-3">
                                <div class="col-12">
                                    <div id="gallery-selection-checklist" class="checklist-container" data-selection-type="single">
                                        ${collection.items.map(item => {
                                            return `<div class="checklist-item" data-gallery-id="${item.id}">${item.name}</div>`;
                                        }).join('\n')}
                                    </div>
                                </div>
                            </div>`,
                        Buttons: [{
                            Text: localization.translate('Select'),
                            Class: 'btn-primary-2',
                            Callback: () => {
                                const galleryId = $('#gallery-selection-checklist .checklist-item.selected').map((index, item) => { return $(item).data('gallery-id'); }).get()[0] ?? 0;
                                if (galleryId !== undefined && !isNaN(galleryId) && parseInt(galleryId) > 0) {
                                    callback(galleryId)
                                } else {
                                    displayMessage(localization.translate('Gallery_Selection'), localization.translate('Please_Select_Gallery'), null, () => {
                                        this.showGallerySelectorPopup(collectionId, callback);
                                    });
                                }
                            }
                        }, {
                            Text: localization.translate('Close')
                        }]
                    });
                } else {
                    displayMessage(localization.translate('Gallery_Selection'), localization.translate('Failed_Get_Gallery_List'));
                }
            })
            .fail((xhr, error) => {
                displayMessage(localization.translate('Gallery_Selection'), localization.translate('Failed_Get_Gallery_List'), [error]);
            });
    }

    setGalleryId(input, galleryId) {
        input.attr('data-post-gallery-id', galleryId);
    }

    // Exact types, not image/*: iOS Safari then converts HEIC photos to JPEG on upload.
    setGalleryMode(input) {
        input.attr('accept', 'image/jpeg,image/png,video/mp4,video/quicktime');
        input.attr('multiple', '');
        input.removeAttr('capture');
    }

    setCameraMode(input) {
        input.attr('accept', 'image/jpeg,image/png');
        input.attr('capture', 'environment');
        input.removeAttr('multiple');
    }

    highlight(e) {
        $(e.target).closest('.upload_drop').addClass('highlight');
    }

    unhighlight(e) {
        $(e.target).closest('.upload_drop').removeClass('highlight');
    }

    getInputAndGalleryRefs(element) {
        const zone = element.closest('fieldset.upload_drop') || false;
        const gallery = zone ? zone.querySelector('.upload_gallery') : false;
        const input = zone ? zone.querySelector('input[type="file"]') : false;
        return { input, gallery };
    }

    handleDrop(event) {
        const dataRefs = this.getInputAndGalleryRefs(event.target);
        dataRefs.files = event.dataTransfer.files;

        if (this.isIdentityRequired()) {
            displayIdentityCheck(true, () => {
                this.handleFiles(dataRefs);
            });
        } else {
            const galleryId = dataRefs.input.getAttribute('data-post-gallery-id');
            if (this.isCollection() && (galleryId === undefined || galleryId === '0')) {
                const collectionId = dataRefs.input.getAttribute('data-post-collection-id');
                this.showGallerySelectorPopup(collectionId, (id) => {
                    if (id !== undefined && id > 0) {
                        this.setGalleryId($(dataRefs.input), id);
                    }

                    this.handleFiles(dataRefs);
                });
            } else {
                this.handleFiles(dataRefs);
            }
        }
    }

    initializeDropZones() {
        const dropZones = document.querySelectorAll('fieldset.upload_drop');

        dropZones.forEach(zone => {
            this.setupEventHandlers(zone);
        });
    }

    setupEventHandlers(zone) {
        const dataRefs = this.getInputAndGalleryRefs(zone);

        if (!dataRefs.input) return;

        // Prevent default drag behaviors
        ['dragenter', 'dragover', 'dragleave', 'drop'].forEach(eventName => {
            zone.addEventListener(eventName, preventDefaults, false);
            document.body.addEventListener(eventName, preventDefaults, false);
        });

        // Open file browser on drop area click
        ['click', 'touch'].forEach(eventName => {
            zone.addEventListener(eventName, (e) => this.triggerSelector(e), false);
        });

        // Highlighting drop area when item is dragged over it
        ['dragenter', 'dragover'].forEach(eventName => {
            zone.addEventListener(eventName, (e) => this.highlight(e), false);
        });

        ['dragleave', 'drop'].forEach(eventName => {
            zone.addEventListener(eventName, (e) => this.unhighlight(e), false);
        });

        // Handle dropped files
        zone.addEventListener('drop', (e) => this.handleDrop(e), false);

        // Handle browse selected files
        dataRefs.input.addEventListener('change', (event) => {
            dataRefs.files = event.target.files;
            // Wedding: wait until the guest's sign-in has finished, so the upload is tied to their account.
            Promise.resolve(window.weddingJoining).catch(() => null).then(() => this.handleFiles(dataRefs));
        }, false);
    }

    isImageFile(file) {
        return file.type.toLowerCase().startsWith('image/');
    }

    isVideoFile(file) {
        return file.type.toLowerCase().startsWith('video/');
    }

    async handleFiles(dataRefs) {
        let files = [...dataRefs.files];

        // Remove unaccepted file types
        files = files.filter(item => {
            const isAllowed = this.isImageFile(item) || this.isVideoFile(item);
            if (!isAllowed) {
                console.log(`File type '${item.type}' is not allowed. Filename: '${item.name}'`);
            }
            return isAllowed;
        });

        if (!files.length) return;

        dataRefs.files = files;
        await this.imageUpload(dataRefs);
    }

    async imageUpload(dataRefs) {
        if (this.isIdentityRequired()) {
            displayIdentityCheck(true, () => {
                dataRefs.input.click();
            });
            return;
        }

        // Multiple source routes, so double check validity
        if (!dataRefs.files || !dataRefs.input) {
            displayMessage(
                localization.translate('Upload'),
                localization.translate('Upload_No_Files_Detected')
            );
            return;
        }

        const token = $('form.file-uploader-form input[name=\'__RequestVerificationToken\']').val();
        const collectionId = dataRefs.input.getAttribute('data-post-collection-id');
        const galleryId = dataRefs.input.getAttribute('data-post-gallery-id');
        const secretKey = dataRefs.input.getAttribute('data-post-key');

        if (!galleryId) {
            displayMessage(
                localization.translate('Upload'),
                localization.translate('Upload_Invalid_Gallery_Detected')
            );
            return;
        }

        if (this.isCollection() && (galleryId === undefined || galleryId === '0')) {
            this.showGallerySelectorPopup(collectionId, (id) => {
                if (id !== undefined && id > 0) {
                    this.setGalleryId($(dataRefs.input), id);
                }

                dataRefs.input.click();
            });
            return;
        }

        let uploadedCount = 0;
        let requiresReview = true;
        let errors = [];

        const processFileUpload = async (requestId, fileIndex) => {
            if (fileIndex < dataRefs.files.length) {
                const uploadId = crypto.randomUUID();
                displayLoader(`${localization.translate('Upload_Progress')} ${fileIndex + 1}/${dataRefs.files.length}...<br/><br/><span id="file-upload-progress">0%</span>`);
                await processFileChunk(requestId, fileIndex, uploadId, 0);
            } else {
                handleUploadComplete(requestId);
            }
        };

        const processFileChunk = async (requestId, fileIndex, uploadId, chunkId, currentAttempt = 0) => {
            const start = chunkId * this.chunk_size;
            const end = Math.min(start + this.chunk_size, dataRefs.files[fileIndex].size);
            const chunk = dataRefs.files[fileIndex].slice(start, end);
            const totalChunks = Math.ceil(dataRefs.files[fileIndex].size / this.chunk_size);
            const checksum = await getFileChecksum(dataRefs.files[fileIndex]);

            const formData = new FormData();
            formData.append('__RequestVerificationToken', token);
            formData.append('RequestId', requestId);
            formData.append('UploadId', uploadId);
            formData.append('CollectionId', collectionId);
            formData.append('GalleryId', galleryId);
            formData.append('SecretKey', secretKey);
            formData.append('File', chunk, dataRefs.files[fileIndex].name);
            formData.append('FileSize', dataRefs.files[fileIndex].size);
            formData.append('FileChecksum', checksum);
            formData.append('ChunkIndex', chunkId);
            formData.append('TotalChunks', totalChunks);

            $.ajax({
                url: '/Gallery/UploadFileChunk',
                type: 'POST',
                data: formData,
                async: true,
                cache: false,
                contentType: false,
                dataType: 'json',
                processData: false,
                success: (response) => {
                    if (response?.success === true) {
                        if (response?.complete === true) {
                            uploadedCount++;
                            processFileUpload(requestId, fileIndex + 1);
                        } else {
                            processFileChunk(requestId, fileIndex, uploadId, chunkId + 1);
                        }
                    } else if (response?.errors?.length > 0) {
                        errors.push(response.errors);
                        processFileUpload(requestId, fileIndex + 1);
                    }
                },
                error: (jqXHR, textStatus, errorThrown) => {
                    try {
                        const response = JSON.parse(jqXHR.responseText);
                        console.error(response);
                        errors.push(response.errors ?? []);
                    } catch { }
                    processFileUpload(requestId, fileIndex + 1);
                },
                xhr: () => {
                    const xhr = new window.XMLHttpRequest();

                    xhr.upload.addEventListener("progress", (evt) => {
                        if (evt.lengthComputable) {
                            const percentComplete = Math.floor((evt.loaded / evt.total) * 100);
                            const progressElement = $('span#file-upload-progress');
                            if (progressElement.length > 0) {
                                progressElement.text(`(${percentComplete}%)`);
                            }
                        }
                    }, false);

                    xhr.upload.addEventListener("error", (evt) => {
                        console.error(evt);
                        if (currentAttempt < this.maxRetries) {
                            setTimeout(() => {
                                console.log(`File chunk failed to upload. Retrying... (Attempt: ${currentAttempt})`);
                                processFileChunk(requestId, fileIndex, uploadId, chunkId, currentAttempt + 1);
                            }, this.retryDelay);
                        } else {
                            console.log(`File chunk failed to upload multiple times. Aborting...`);
                            displayMessage(localization.translate('Upload'), localization.translate('Upload_Failed'), errors);
                        }
                    }, false);

                    return xhr;
                },
            });
        };

        const handleUploadComplete = (requestId) => {
            hideLoader();

            if (this.isCollection()) {
                this.setGalleryId($(dataRefs.input), '0');
            }

            if (uploadedCount > 0) {
                const formData = new FormData();
                formData.append('RequestId', requestId);
                formData.append('CollectionId', collectionId);
                formData.append('GalleryId', galleryId);
                formData.append('SecretKey', secretKey);
                formData.append('UploadCount', uploadedCount);

                setTimeout(() => {
                    $.ajax({
                        url: '/Gallery/UploadCompleted',
                        type: 'POST',
                        data: formData,
                        async: true,
                        cache: false,
                        contentType: false,
                        dataType: 'json',
                        processData: false,
                        success: (response) => {
                            dataRefs.input.value = '';

                            const counter = $('.review-counter');
                            if (counter.length > 0) {
                                counter.find('.review-counter-total').text(response.counters.total);
                                counter.find('.review-counter-approved').text(response.counters.approved);
                                counter.find('.review-counter-pending').text(response.counters.pending);
                            }

                            refreshGalleryPage();
                            document.dispatchEvent(new CustomEvent('wedding:uploaded', { detail: { count: uploadedCount, errors } }));
                            if (window.weddingHandlesUploads === true) {
                                return;
                            }

                            if (response.requiresReview) {
                                displayMessage(localization.translate('Upload'), localization.translate('Upload_Success_Pending_Review'), errors);
                            } else {
                                displayMessage(localization.translate('Upload'), localization.translate('Upload_Success'), errors);
                            }
                        },
                        error: (jqXHR, textStatus, errorThrown) => {
                            try {
                                const response = JSON.parse(jqXHR.responseText);
                                console.error(response);
                                errors.push(response.errors ?? []);
                            } catch { }
                            displayMessage(localization.translate('Upload'), localization.translate('Upload_Failed'), errors ?? []);
                        }
                    });
                }, 500);
            } else {
                displayMessage(localization.translate('Upload'), localization.translate('Upload_Failed'), errors);
            }
        }

        const requestId = crypto.randomUUID();
        await processFileUpload(requestId, 0);
    }
}

const galleryUpload = new UploadBox();

export default galleryUpload;